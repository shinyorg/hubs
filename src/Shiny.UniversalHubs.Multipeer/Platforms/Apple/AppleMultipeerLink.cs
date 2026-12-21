using System.Collections.Concurrent;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Foundation;
using Microsoft.Extensions.Logging;
using MultipeerConnectivity;
using ObjCRuntime;
using Security;

namespace Shiny.UniversalHubs;

/// <summary>
/// The Multipeer radio on iOS, Mac Catalyst and macOS. Hosts advertise with a persisted MCPeerID (a new one each launch
/// shows up twice in browsers), put every invitation to the app's acceptor - before answering it, or when the peer
/// presents its certificate - into a session of its own, and both ends require encryption.
/// </summary>
internal sealed class AppleMultipeerLink(ILogger<AppleMultipeerLink>? logger = null) : IMultipeerLink
{
    const string PeerKey = "shiny.universalhubs.multipeer.peer";
    readonly ConcurrentDictionary<string, bool> checkedPlist = new(StringComparer.Ordinal);


    public bool IsSupported => true;


    public IDisposable Advertise(string serviceType, string displayName, IReadOnlyDictionary<string, string> info, MultipeerAdvertising advertising)
    {
        this.CheckPlist(serviceType);

        var me = HostPeer(displayName);
        var advertiser = new MCNearbyServiceAdvertiser(me, ToDictionary(info), serviceType);
        var handler = new AdvertiserDelegate(me, advertising, logger);
        advertiser.Delegate = handler;
        advertiser.StartAdvertisingPeer();

        return Disposable.Create(() =>
        {
            advertiser.StopAdvertisingPeer();
            advertiser.Delegate = null!;
            GC.KeepAlive(handler);
            advertiser.Dispose();
        });
    }


    public IObservable<MultipeerSighting> Browse(string serviceType, string displayName) => Observable.Create<MultipeerSighting>(observer =>
    {
        this.CheckPlist(serviceType);

        var me = new MCPeerID(displayName);
        var browser = new MCNearbyServiceBrowser(me, serviceType);
        var handler = new BrowserDelegate(me, observer, logger);
        browser.Delegate = handler;
        browser.StartBrowsingForPeers();

        // the browser itself stays alive in each sighting: invitations go out through the browser that found the peer
        return () =>
        {
            browser.StopBrowsingForPeers();
            GC.KeepAlive(handler);
        };
    });


    public async Task<IPeerConnection> Connect(object peer, MultipeerInvite invite, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var found = peer as BrowsedPeer ?? throw new ArgumentException("Not a peer this link browsed", nameof(peer));

        var session = CreateSession(found.Me, invite.SecurityIdentity);
        var connection = new AppleMultipeerConnection(session, found.Peer, logger);
        using var context = invite.Context is { Length: > 0 } bytes ? NSData.FromArray(bytes) : null;
        found.Browser.InvitePeer(found.Peer, session, context, timeout.TotalSeconds);
        try
        {
            await connection.Connected.WaitAsync(timeout + TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex)
        {
            connection.Dispose();
            throw ex is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? ex
                : new HubException($"Could not connect to {found.Peer.DisplayName} over Multipeer: {ex.Message}", ex);
        }
    }


    /// <summary>
    /// A session that requires encryption, under <paramref name="identity"/> when there is one: a SecIdentity, then any
    /// intermediate SecCertificates
    /// </summary>
    static MCSession CreateSession(MCPeerID me, IReadOnlyList<object>? identity)
    {
        // no identity - the binding passes a null one through as nil (only the certificate overload rejects it)
        if (identity is not { Count: > 0 })
            return new MCSession(me, null!, MCEncryptionPreference.Required);

        var secIdentity = identity[0] as SecIdentity
            ?? throw new ArgumentException("A Multipeer SecurityIdentity starts with a SecIdentity");
        var chain = identity.Skip(1).Select(x => x as SecCertificate ?? throw new ArgumentException("A Multipeer SecurityIdentity is a SecIdentity followed by SecCertificates")).ToArray();
        return chain.Length == 0
            ? new MCSession(me, secIdentity, MCEncryptionPreference.Required)
            : new MCSession(me, secIdentity, chain, MCEncryptionPreference.Required);
    }


    /// <summary>
    /// The host's peer, kept across launches so browsers don't list it twice. A new name is a new peer.
    /// </summary>
    MCPeerID HostPeer(string displayName)
    {
        var defaults = NSUserDefaults.StandardUserDefaults;
        try
        {
            if (defaults.DataForKey(PeerKey) is { } data
                && NSKeyedUnarchiver.GetUnarchivedObject(new Class("MCPeerID"), data, out _) is MCPeerID saved
                && saved.DisplayName == displayName)
            {
                return saved;
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Could not read the saved Multipeer peer");
        }

        var peer = new MCPeerID(displayName);
        try
        {
            if (NSKeyedArchiver.GetArchivedData(peer, true, out _) is { } archived)
                defaults.SetValueForKey(archived, new NSString(PeerKey));
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Could not save the Multipeer peer");
        }
        return peer;
    }


    /// <summary>
    /// Without NSBonjourServices entries for the type (and a local network usage description) iOS finds nothing and says
    /// nothing - so say it here, once per service type
    /// </summary>
    void CheckPlist(string serviceType)
    {
        if (logger == null || !this.checkedPlist.TryAdd(serviceType, true))
            return;

        var info = NSBundle.MainBundle.InfoDictionary;
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var bonjourKey = new NSString("NSBonjourServices");
        using var localNetworkKey = new NSString("NSLocalNetworkUsageDescription");
        if (info?.ObjectForKey(bonjourKey) is NSArray services)
        {
            for (nuint i = 0; i < services.Count; i++)
                declared.Add(services.GetItem<NSObject>(i)?.ToString() ?? String.Empty);
        }

        var missing = MultipeerProtocol.BonjourServices(serviceType).Where(x => !declared.Contains(x)).ToList();
        if (missing.Count > 0)
            logger.LogWarning("Info.plist NSBonjourServices is missing {Missing} - Multipeer discovery will find nothing", String.Join(" and ", missing));

        if (info?.ObjectForKey(localNetworkKey) == null)
            logger.LogWarning("Info.plist has no NSLocalNetworkUsageDescription - Multipeer needs local network access");
    }


    static NSDictionary ToDictionary(IReadOnlyDictionary<string, string> info)
    {
        var dictionary = new NSMutableDictionary();
        foreach (var pair in info)
            dictionary[new NSString(pair.Key)] = new NSString(pair.Value);
        return dictionary;
    }


    static IReadOnlyDictionary<string, string> FromDictionary(NSDictionary? info)
    {
        var dictionary = new Dictionary<string, string>(StringComparer.Ordinal);
        if (info != null)
        {
            foreach (var key in info.Keys)
                dictionary[key.ToString()] = info[key]?.ToString() ?? String.Empty;
        }
        return dictionary;
    }


    sealed class AdvertiserDelegate(MCPeerID me, MultipeerAdvertising advertising, ILogger? logger) : MCNearbyServiceAdvertiserDelegate
    {
        public override void DidReceiveInvitationFromPeer(MCNearbyServiceAdvertiser advertiser, MCPeerID peerID, NSData? context, MCNearbyServiceAdvertiserInvitationHandler invitationHandler)
        {
            var bytes = context is { Length: > 0 } ? context.ToArray() : null;
            if (advertising.VerifyCertificates)
            {
                // decided when the peer presents its certificate: the session exists, but no hub session until then
                var session = CreateSession(me, advertising.SecurityIdentity);
                AppleMultipeerConnection? connection = null;
                connection = new AppleMultipeerConnection(session, peerID, logger, certificates => this.Decide(connection!, new MultipeerInvitation(peerID.DisplayName, bytes, certificates)));
                invitationHandler(true, session);
                return;
            }
            _ = this.Answer(peerID, bytes, invitationHandler);
        }


        /// <summary>
        /// The acceptor decides before the invitation is answered - refused, there is never a session. The handler may be
        /// called later, from any thread.
        /// </summary>
        async Task Answer(MCPeerID peerID, byte[]? context, MCNearbyServiceAdvertiserInvitationHandler invitationHandler)
        {
            var result = await Ask(new MultipeerInvitation(peerID.DisplayName, context, null)).ConfigureAwait(false);
            if (!result.IsAccepted)
            {
                logger?.LogInformation("Declined a Multipeer invitation from {Peer}: {Reason}", peerID.DisplayName, result.Reason);
                invitationHandler(false, null!);
                return;
            }

            // a session per client: no 8-peer cap, and clients never mesh with each other
            var session = CreateSession(me, advertising.SecurityIdentity);
            var connection = new AppleMultipeerConnection(session, peerID, logger);
            invitationHandler(true, session);
            advertising.Accepted(connection, result);
        }


        /// <summary>
        /// The peer presented its certificate (or none): the acceptor's answer is the certificate check's
        /// </summary>
        async Task<bool> Decide(AppleMultipeerConnection connection, MultipeerInvitation invitation)
        {
            var result = await Ask(invitation).ConfigureAwait(false);
            if (result.IsAccepted)
                advertising.Accepted(connection, result);
            else
                logger?.LogInformation("Refused {Peer}'s Multipeer certificate: {Reason}", invitation.DisplayName, result.Reason);
            return result.IsAccepted;
        }


        async Task<HubAcceptResult> Ask(MultipeerInvitation invitation)
        {
            try
            {
                return await advertising.Accept(invitation).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not decide a Multipeer invitation from {Peer}", invitation.DisplayName);
                return HubAcceptResult.Reject("Not accepted");
            }
        }

        public override void DidNotStartAdvertisingPeer(MCNearbyServiceAdvertiser advertiser, NSError error)
            => logger?.LogError("Multipeer advertising did not start: {Error}", error.LocalizedDescription);
    }


    sealed class BrowserDelegate(MCPeerID me, IObserver<MultipeerSighting> observer, ILogger? logger) : MCNearbyServiceBrowserDelegate
    {
        public override void FoundPeer(MCNearbyServiceBrowser browser, MCPeerID peerID, NSDictionary? info)
            => observer.OnNext(new MultipeerSighting(new BrowsedPeer(browser, me, peerID), peerID.DisplayName, FromDictionary(info)));

        public override void LostPeer(MCNearbyServiceBrowser browser, MCPeerID peerID)
            => observer.OnNext(new MultipeerSighting(new BrowsedPeer(browser, me, peerID), peerID.DisplayName, null));

        public override void DidNotStartBrowsingForPeers(MCNearbyServiceBrowser browser, NSError error)
        {
            logger?.LogError("Multipeer browsing did not start: {Error}", error.LocalizedDescription);
            observer.OnError(new HubException($"Multipeer browsing did not start: {error.LocalizedDescription}"));
        }
    }


    /// <summary>
    /// A browsed peer. Equal for the same native peer, so a lost sighting matches its found one.
    /// </summary>
    sealed class BrowsedPeer(MCNearbyServiceBrowser browser, MCPeerID me, MCPeerID peer)
    {
        public MCNearbyServiceBrowser Browser => browser;
        public MCPeerID Me => me;
        public MCPeerID Peer => peer;

        public override bool Equals(object? obj) => obj is BrowsedPeer other && other.Peer.IsEqual(this.Peer);
        public override int GetHashCode() => (int)this.Peer.GetNativeHash();
    }
}


/// <summary>
/// One MCSession with one remote peer
/// </summary>
internal sealed class AppleMultipeerConnection : PeerConnectionBase
{
    // the platform encrypts every session
    public override bool IsEncrypted => true;

    readonly MCSession session;
    readonly MCPeerID remote;
    readonly ILogger? logger;
    readonly SessionDelegate handler;
    readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ConcurrentDictionary<string, NSProgress> receiving = new(StringComparer.Ordinal);
    int disposed;


    readonly Func<IReadOnlyList<byte[]>, Task<bool>>? verify;
    int verified;


    /// <param name="verify">
    /// Decides the peer's certificate chain (DER; empty when it presented none) - null accepts any. Called once, when the peer
    /// presents it - or, should the platform connect without asking, when it connects.
    /// </param>
    public AppleMultipeerConnection(MCSession session, MCPeerID remote, ILogger? logger, Func<IReadOnlyList<byte[]>, Task<bool>>? verify = null)
    {
        this.session = session;
        this.remote = remote;
        this.logger = logger;
        this.verify = verify;
        this.handler = new SessionDelegate(this);
        session.Delegate = this.handler;
    }


    public override string RemoteName => this.remote.DisplayName;

    /// <summary>
    /// Completes once the remote peer is connected; fails if it never is
    /// </summary>
    public Task Connected => this.connected.Task;


    public override void Send(byte[] message)
    {
        if (this.IsClosed)
            throw new HubDisconnectedException("The Multipeer session has ended");

        using var data = NSData.FromArray(message);
        if (!this.session.SendData(data, [this.remote], MCSessionSendDataMode.Reliable, out var error))
            throw new HubException($"Multipeer send failed: {error?.LocalizedDescription ?? "unknown error"}");
    }


    public override async Task SendFile(string path, string name, Action<double>? progress, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = this.session.SendResource(NSUrl.FromFilename(path), name, this.remote, error =>
        {
            if (error == null)
                done.TrySetResult();
            else
                done.TrySetException(new HubException($"Multipeer file transfer failed: {error.LocalizedDescription}"));
        });
        if (sending == null)
            throw new HubException("Multipeer would not send the file");

        using var cancel = cancellationToken.Register(() => sending.Cancel());
        while (!done.Task.IsCompleted)
        {
            progress?.Invoke(sending.FractionCompleted);
            await Task.WhenAny(done.Task, Task.Delay(250, CancellationToken.None)).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        await done.Task.ConfigureAwait(false);
        progress?.Invoke(1);
    }


    public override void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        this.session.Disconnect();
        this.Gone();
    }


    void Gone()
    {
        this.connected.TrySetException(new HubException("The peer did not connect"));
        foreach (var progress in this.receiving.Values)
            progress.Cancel();
        this.receiving.Clear();
        this.RaiseClosed();
    }


    void StateChanged(MCPeerID peer, MCSessionState state)
    {
        if (!peer.IsEqual(this.remote))
            return;

        this.logger?.LogDebug("Multipeer session with {Peer}: {State}", peer.DisplayName, state);
        switch (state)
        {
            case MCSessionState.Connected:
                // a peer is decided before it's in - if no certificate check came, it is decided now, with no chain
                if (this.verify != null && Interlocked.Exchange(ref this.verified, 1) == 0)
                    _ = this.VerifyLate();
                this.connected.TrySetResult();
                break;

            case MCSessionState.NotConnected:
                this.session.Delegate = null!;
                this.Gone();
                break;
        }
    }


    async Task VerifyLate()
    {
        if (!await this.Verify([]).ConfigureAwait(false))
            this.Dispose();
    }


    async Task<bool> Verify(IReadOnlyList<byte[]> chain)
    {
        try
        {
            return await this.verify!(chain).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "Could not decide {Peer}'s certificate", this.remote.DisplayName);
            return false;
        }
    }


    void CertificateReceived(SecCertificate[]? certificate, MCPeerID peer, Action<bool> certificateHandler)
    {
        if (this.verify == null || !peer.IsEqual(this.remote))
        {
            certificateHandler(true);
            return;
        }
        if (Interlocked.Exchange(ref this.verified, 1) == 1)
        {
            certificateHandler(true);
            return;
        }

        var chain = (certificate ?? []).Select(x => x.DerData.ToArray()).ToList();
        _ = Task.Run(async () => certificateHandler(await this.Verify(chain).ConfigureAwait(false)));
    }


    void ResourceStarted(string name, NSProgress progress)
    {
        this.receiving[name] = progress;
        _ = Task.Run(async () =>
        {
            while (this.receiving.ContainsKey(name))
            {
                this.RaiseFileProgress(name, progress.FractionCompleted);
                await Task.Delay(250).ConfigureAwait(false);
            }
        });
    }


    void ResourceFinished(string name, NSUrl? localUrl, NSError? error)
    {
        this.receiving.TryRemove(name, out _);
        if (error != null || localUrl?.Path is not { } source)
        {
            this.RaiseFileReceived(name, null, new HubException(error?.LocalizedDescription ?? "The file did not arrive"));
            return;
        }

        // Multipeer deletes its copy as soon as this callback returns
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "shiny-multipeer-" + Guid.NewGuid().ToString("N"));
            File.Copy(source, path);
            this.RaiseFileReceived(name, path, null);
        }
        catch (Exception ex)
        {
            this.RaiseFileReceived(name, null, ex);
        }
    }


    sealed class SessionDelegate(AppleMultipeerConnection connection) : MCSessionDelegate
    {
        public override void DidChangeState(MCSession session, MCPeerID peerID, MCSessionState state)
            => connection.StateChanged(peerID, state);

        public override void DidReceiveData(MCSession session, NSData data, MCPeerID peerID)
            => connection.RaiseReceived(data.ToArray());

        public override void DidReceiveStream(MCSession session, NSInputStream stream, string streamName, MCPeerID peerID)
            => stream.Close();   // hubs don't use Multipeer streams

        public override void DidStartReceivingResource(MCSession session, string resourceName, MCPeerID fromPeer, NSProgress progress)
            => connection.ResourceStarted(resourceName, progress);

        public override void DidFinishReceivingResource(MCSession session, string resourceName, MCPeerID fromPeer, NSUrl? localUrl, NSError? error)
            => connection.ResourceFinished(resourceName, localUrl, error);

        // the host's acceptor decides here when it verifies certificates; every other session accepts the peer's, as
        // Multipeer does with no handler. The answer goes through the handler - the binding's bool return (the native
        // method returns nothing) is ignored.
        public override bool DidReceiveCertificate(MCSession session, SecCertificate[]? certificate, MCPeerID peerID, Action<bool> certificateHandler)
        {
            connection.CertificateReceived(certificate, peerID, certificateHandler);
            return true;
        }
    }
}
