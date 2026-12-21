using System.ComponentModel;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs;

/// <summary>
/// Carries a hub client's calls over a transport other than BLE (Wi-Fi, ...). Created per connection by
/// <see cref="HubProxy.ConnectExternal"/>; the generated proxy, events and file methods work unchanged on top of it.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IHubConnectionTransport
{
    /// <summary>
    /// Opens the connection and runs the handshake. A refusal comes back as an ack with Accepted = false.
    /// </summary>
    Task<HandshakeAck> Handshake(HandshakeInfo info, CancellationToken cancellationToken);

    /// <summary>
    /// <paramref name="arguments"/> is the encoded argument list (see <see cref="HubArgumentWriter"/>). Returns the serialized
    /// result, empty for a method returning Task. A hub failure is thrown as <see cref="HubRemoteException"/>.
    /// </summary>
    Task<ReadOnlyMemory<byte>> Invoke(string method, byte[] arguments, CancellationToken cancellationToken);

    /// <summary>
    /// A one-way call: sends it and returns, with no word of how it went. Throws when it can't be sent, except a
    /// <see cref="HubDelivery.Latest"/> one, which is dropped - a newer one follows. Without this it is an ordinary call
    /// whose reply is ignored.
    /// </summary>
    void Send(string method, byte[] arguments, HubMessageDelivery delivery)
        => _ = this.Invoke(method, arguments, CancellationToken.None).ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);

    IAsyncEnumerable<ReadOnlyMemory<byte>> Stream(string method, byte[] arguments, CancellationToken cancellationToken);

    /// <summary>
    /// Gives the client a new name on the host. A refusal is thrown as <see cref="HubRemoteException"/> of type
    /// <see cref="HubRemoteException.RenameRefused"/>.
    /// </summary>
    Task Rename(string? name, CancellationToken cancellationToken)
        => throw new NotSupportedException("This transport can't rename a client");

    /// <summary>
    /// Whether this connection can move files
    /// </summary>
    bool CanTransferFiles { get; }

    Task<HubFileTransferResult> Upload(Stream source, long length, string remoteFileName, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken);
    Task<HubFileTransferResult> Download(string remoteFileName, Stream destination, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// The app is leaving - tell the host and close. Not called when the transport reported the close itself.
    /// </summary>
    Task Close(CancellationToken cancellationToken);

    /// <summary>
    /// Whether this connection can open a media channel
    /// </summary>
    bool CanOpenMediaChannel => false;

    /// <summary>
    /// Opens this connection's media channel. HubProxy serializes the calls, returns an open channel it already has
    /// instead of calling again, and closes the channel when the connection ends.
    /// </summary>
    Task<IHubMediaChannel> OpenMediaChannel(CancellationToken cancellationToken)
        => throw new NotSupportedException("This transport can't open a media channel");

    /// <summary>
    /// Whether a client that pairs (<c>o.Pairing(...)</c>) can use this link: it talks to the host over a secure link only.
    /// Without it such a client refuses the transport.
    /// </summary>
    internal bool CanPair => false;

    /// <summary>
    /// Whether <see cref="Ping"/> can measure the round trip - the host said it answers pings in its handshake reply
    /// </summary>
    bool CanPing => false;

    /// <summary>
    /// One round trip to the host and back, answered by the host's core with no hub code. It travels with everything else
    /// on the link, ahead of what is waiting to be sent. Returns the host's running clock when it answered (its zero means
    /// nothing here), or null when the host doesn't say.
    /// </summary>
    Task<TimeSpan?> Ping(CancellationToken cancellationToken)
        => throw new NotSupportedException("This transport can't measure latency");

    /// <summary>
    /// The received signal strength of the link to the host in dBm - null when the transport has no such number (only a
    /// radio link the app can read, like Bluetooth, does)
    /// </summary>
    Task<int?> ReadSignalStrength(CancellationToken cancellationToken) => Task.FromResult<int?>(null);

    /// <summary>
    /// How this connection carries lanes (files, media and stream arguments), once the handshake is done - null when the
    /// transport or the host can't
    /// </summary>
    HubLaneSettings? Lanes => null;

    /// <summary>
    /// Sends a lane message, in order with the others of its lane. Completes when its payload may be used again, and holds
    /// a fast sender back meanwhile; <see cref="HubLaneClass.Control"/> doesn't wait. Pass what the host sends to
    /// <see cref="IHubConnectionTransportEvents.LaneReceived"/>.
    /// </summary>
    ValueTask SendLane(HubLaneMessage message)
        => throw new NotSupportedException("This transport can't carry files, media or streams");
}


/// <summary>
/// What a transport reports back to the hub client
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IHubConnectionTransportEvents
{
    /// <summary>
    /// A push from the host. Call in the order received - pushes are raised one at a time, in that order.
    /// </summary>
    void Pushed(string eventName, ReadOnlyMemory<byte> arguments);

    /// <summary>
    /// The host has a new name. Call in order with <see cref="Pushed"/>.
    /// </summary>
    void HostRenamed(string? hostName);

    /// <summary>
    /// The connection ended without the app asking (the host disconnected the client, or the link was lost), and why
    /// </summary>
    void Closed(HubDisconnect disconnect);

    /// <summary>
    /// The link dropped and the transport is getting the connection back (<see cref="HubClientStatus.Reconnecting"/>).
    /// Follow it with <see cref="Reconnected"/>, or <see cref="Closed"/> when it gives up.
    /// </summary>
    void Reconnecting(HubDisconnect drop) { }

    /// <summary>
    /// The transport is back on the same connection after <see cref="Reconnecting"/>
    /// </summary>
    void Reconnected() { }

    /// <summary>
    /// The host called a client handler (a contract delegate property). Returns the serialized answer - null for a handler
    /// returning Task - for the transport to send back; a failed or missing handler throws, and the transport relays the
    /// exception's type and message. Calls run concurrently with each other and with pushes. Cancel
    /// <paramref name="cancellationToken"/> when the host stops waiting or the link goes.
    /// </summary>
    Task<byte[]?> Call(string name, ReadOnlyMemory<byte> arguments, CancellationToken cancellationToken)
        => throw new NotSupportedException("This client doesn't answer client calls");

    /// <summary>
    /// A lane message from the host, in the order received (see <see cref="IHubConnectionTransport.Lanes"/>). Doesn't wait.
    /// </summary>
    void LaneReceived(HubLaneMessage message) { }
}
