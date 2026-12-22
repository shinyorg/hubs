using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// The app's say over who gets in, on every transport - one hook, called by each transport at the earliest point it can
/// still say no, before a hub session exists: the HTTP request before its upgrade, the Multipeer invitation (or the
/// certificate the peer presents), the Nearby connection request, the BLE handshake. It decides yes or no and who the peer
/// is from what that transport can vouch for (<see cref="HubAcceptContext.Evidence"/>); the identity it accepts with
/// becomes the connection's <see cref="HubConnectedClient.HostProperties"/>. Register one with
/// <c>server.Accept(...)</c> or <c>server.Accept&lt;TAcceptor&gt;()</c> (or as an <see cref="IHubAcceptor"/> in the container).
/// Without one, every transport accepts as before. ValidateClient still runs afterwards, for the handshake's own checks.
/// </summary>
public interface IHubAcceptor
{
    /// <summary>
    /// Accept (with what the app knows about the peer) or refuse. It may wait - for the user to compare Nearby's digits,
    /// say - until <see cref="UniversalServerOptions.AcceptTimeout"/>, after which the peer is refused and
    /// <paramref name="cancellationToken"/> cancels. An exception refuses the peer too.
    /// </summary>
    ValueTask<HubAcceptResult> AcceptAsync(HubAcceptContext context, CancellationToken cancellationToken);
}


/// <summary>
/// Who wants in, as the transport sees them before any session exists
/// </summary>
/// <param name="Transport">The transport they came in on - its type is its identity (eg. <c>context.Transport is NearbyHostTransport</c>)</param>
/// <param name="RemoteId">The transport's id for the peer: the HTTP connection, the Multipeer display name, the Nearby endpoint id, the BLE central</param>
public sealed record HubAcceptContext(IHubTransport Transport, string RemoteId)
{
    /// <summary>
    /// The hub they asked for - null when the transport accepts a device before it knows which hub (Nearby: one connection
    /// per device carries every hub; Multipeer: a client older than this version doesn't say), or when no running hub of
    /// that name is served over this transport (the handshake refuses it anyway)
    /// </summary>
    public IHubBinding? Hub { get; init; }

    /// <summary>
    /// The name of the hub they asked for, as they asked for it - set when <see cref="Hub"/> is, and when it names no hub here
    /// </summary>
    public string? HubName { get; init; }

    /// <summary>
    /// A name for the peer in logs and UI: the Multipeer display name, the Nearby endpoint name, the request's remote address
    /// </summary>
    public string? RemoteName { get; init; }

    /// <summary>
    /// What the client sent in its handshake (<c>HubConnectOptions.Properties</c>) when the transport has it by now - BLE
    /// accepts at the handshake, so it does - and null on transports that decide before the handshake (HTTP, Multipeer,
    /// Nearby). The client's word: check it.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Properties { get; init; }

    /// <summary>
    /// What the transport can vouch for, by type: the HTTP request (<c>context.HttpContext()</c>), the Multipeer invitation
    /// (<c>context.Multipeer()</c>), the Nearby connection (<c>context.Nearby()</c>), the BLE central
    /// (<c>context.BluetoothLE()</c>). Null when the transport has none.
    /// </summary>
    public object? Evidence { get; init; }

    /// <summary>
    /// <see cref="Evidence"/> as <typeparamref name="T"/>, null when it isn't one
    /// </summary>
    public T? Get<T>() where T : class => this.Evidence as T;
}


/// <summary>
/// An acceptor's answer
/// </summary>
public sealed record HubAcceptResult
{
    HubAcceptResult(bool accepted, string? reason, bool unauthenticated, IReadOnlyDictionary<string, string>? hostProperties)
    {
        this.IsAccepted = accepted;
        this.Reason = reason;
        this.IsUnauthenticated = unauthenticated;
        this.HostProperties = hostProperties;
    }


    /// <summary>
    /// Accepted with nothing to attach - what every transport does without an acceptor
    /// </summary>
    public static HubAcceptResult Accepted { get; } = new(true, null, false, null);

    /// <summary>
    /// Let them in. <paramref name="hostProperties"/> - who the app decided they are - become the connection's
    /// <see cref="HubConnectedClient.HostProperties"/>: trusted, never on the wire, seen by ValidateClient, GetUserId and
    /// OnConnectedAsync.
    /// </summary>
    public static HubAcceptResult Accept(IReadOnlyDictionary<string, string>? hostProperties = null)
        => hostProperties is not { Count: > 0 } ? Accepted : new(true, null, false, new Dictionary<string, string>(hostProperties));

    /// <summary>
    /// Keep them out: the app knows who they are and they may not come in (HTTP answers 403)
    /// </summary>
    public static HubAcceptResult Reject(string reason) => new(false, Check(reason), false, null);

    /// <summary>
    /// Keep them out: they couldn't be identified (HTTP answers 401). Elsewhere it is the same as <see cref="Reject"/>.
    /// </summary>
    public static HubAcceptResult Unauthenticated(string reason) => new(false, Check(reason), true, null);


    public bool IsAccepted { get; }

    /// <summary>
    /// Why they were refused - the client hears it where the transport can say (the handshake reply, the HTTP body)
    /// </summary>
    public string? Reason { get; }

    /// <summary>
    /// Refused because they couldn't be identified (<see cref="Unauthenticated"/>)
    /// </summary>
    public bool IsUnauthenticated { get; }

    /// <summary>
    /// What the app attached when it accepted - null for nothing
    /// </summary>
    public IReadOnlyDictionary<string, string>? HostProperties { get; }


    static string Check(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return reason;
    }


    /// <summary>
    /// <paramref name="first"/>'s properties, then <paramref name="second"/>'s over them - null when neither has any
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? Merge(IReadOnlyDictionary<string, string>? first, IReadOnlyDictionary<string, string>? second)
    {
        if (first is not { Count: > 0 })
            return second is { Count: > 0 } ? second : null;
        if (second is not { Count: > 0 })
            return first;

        var merged = new Dictionary<string, string>(first);
        foreach (var pair in second)
            merged[pair.Key] = pair.Value;
        return merged;
    }
}


/// <summary>
/// An acceptor written as a function (<c>server.Accept(...)</c>)
/// </summary>
internal sealed class DelegateHubAcceptor(Func<HubAcceptContext, CancellationToken, ValueTask<HubAcceptResult>> accept) : IHubAcceptor
{
    public ValueTask<HubAcceptResult> AcceptAsync(HubAcceptContext context, CancellationToken cancellationToken) => accept(context, cancellationToken);
}


/// <summary>
/// Runs the app's acceptor for the transports: its timeout, its failures, its log
/// </summary>
internal sealed class HubAcceptance(IHubAcceptor? acceptor, UniversalServerOptions options, ILogger? logger, HubMetrics? metrics = null)
{
    internal const string TimedOut = "Not accepted in time";
    internal const string Failed = "Not accepted";

    /// <summary>
    /// Whether the app has an acceptor - without one every transport accepts as it always has
    /// </summary>
    public bool Enabled => acceptor != null;


    public Task<HubAcceptResult> Accept(HubAcceptContext context, CancellationToken cancellationToken)
        => acceptor == null ? Task.FromResult(HubAcceptResult.Accepted) : this.Run(acceptor, context, cancellationToken);


    async Task<HubAcceptResult> Run(IHubAcceptor app, HubAcceptContext context, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (options.AcceptTimeout > TimeSpan.Zero)
            cts.CancelAfter(options.AcceptTimeout);

        var measure = (metrics ?? HubMetrics.Shared).StartAccept(context.HubName, context.Transport.DisplayName);
        Exception? error = null;
        HubAcceptResult? result;
        try
        {
            // an acceptor that ignores its token is still cut off at the timeout
            result = await app.AcceptAsync(context, cts.Token).AsTask().WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            result = HubAcceptResult.Reject(TimedOut);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = HubAcceptResult.Reject("The connection ended before it was accepted");
        }
        catch (Exception ex)
        {
            error = ex;
            // its message stays here - it may say more than the peer should hear
            logger?.LogWarning(ex, "The acceptor failed for {Remote} on {Transport}", context.RemoteName ?? context.RemoteId, context.Transport.DisplayName);
            result = HubAcceptResult.Reject(Failed);
        }

        result ??= HubAcceptResult.Reject(Failed);
        (metrics ?? HubMetrics.Shared).EndAccept(measure, result.IsAccepted, error);
        if (!result.IsAccepted)
            logger?.LogInformation("Refused {Remote} on {Transport} for {Hub}: {Reason}", context.RemoteName ?? context.RemoteId, context.Transport.DisplayName, context.HubName ?? "any hub", result.Reason);

        return result;
    }
}
