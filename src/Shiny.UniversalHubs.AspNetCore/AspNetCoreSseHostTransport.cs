using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Serves hubs on ASP.NET Core without WebSockets, for clients behind proxies that strip WebSocket upgrades: Server-Sent
/// Events down (<c>GET {base path}/{hub name}/sse</c>) and POSTs up, so every message the client sends goes through the
/// app's middleware, authentication and authorization. The same wire as <c>UseHttpSse</c>. Added with
/// <c>hub.UseAspNetCoreSse()</c> (or <c>hub.UseAspNetCore(serverSentEvents: true)</c>) and routed with
/// <c>app.MapUniversalHubs()</c>.
/// </summary>
public sealed class AspNetCoreSseHostTransport : IHubTransport, IDynamicHubTransport
{
    const string LineEvent = "line";
    readonly AspNetCoreHubServer server;
    readonly AspNetCoreHubs hubs = new();
    readonly ConcurrentDictionary<string, SseLine> lines = new();


    internal AspNetCoreSseHostTransport(AspNetCoreHubServer server) => this.server = server;


    public string DisplayName => "HTTP (SSE)";
    public bool IsSupported => true;
    public bool IsRunning(IHubBinding hub) => this.hubs.IsRunning(hub);

    public Task Start(IReadOnlyList<IHubBinding> hubs, CancellationToken cancellationToken)
    {
        this.hubs.Start(hubs);
        this.server.Logger?.LogInformation("ASP.NET Core SSE hosting {Hubs}", String.Join(", ", hubs.Select(x => x.Name)));
        return Task.CompletedTask;
    }

    public Task Stop(IReadOnlyList<IHubBinding> hubs, HubDisconnect disconnect) => this.hubs.Stop(hubs, disconnect);

    object? IDynamicHubTransport.CreateSettings(DynamicHubDefinition definition) => null;

    /// <summary>
    /// The ids of the lines open now
    /// </summary>
    internal IReadOnlyList<string> Lines() => this.lines.Keys.ToList();


    /// <summary>
    /// Opens a hub's event stream from a request the app routed itself. Its POSTs and DELETEs must reach
    /// <see cref="PostAsync"/> and <see cref="HangUpAsync"/> at <c>{this request's path}/{line}</c>.
    /// <see cref="AspNetCoreHubExtensions.MapUniversalHubs"/> does all three. The returned task lasts as long as the event
    /// stream does. Refusals and <paramref name="properties"/> are as <see cref="AspNetCoreHostTransport.AcceptAsync"/>'s.
    /// </summary>
    public Task OpenAsync(HttpContext context, string hubName, IReadOnlyDictionary<string, string>? properties = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(hubName);
        return this.Serve(context, hubName, properties, cancellationToken);
    }

    /// <summary>
    /// A line's next frames: 204 once they're taken in, 404 when there's no such line on that hub, 403 when the line was
    /// opened by another signed-in user, 413 for a body over the largest message, 400 (and the line hung up) for one that
    /// isn't length-prefixed frames
    /// </summary>
    public Task PostAsync(HttpContext context, string hubName, string line)
    {
        ArgumentNullException.ThrowIfNull(context);
        return this.Deliver(context, hubName, line);
    }

    /// <summary>
    /// A line's client hanging up: 204, or 404 when there's no such line on that hub
    /// </summary>
    public Task HangUpAsync(HttpContext context, string hubName, string line)
    {
        ArgumentNullException.ThrowIfNull(context);
        return this.HangUp(context, hubName, line);
    }


    internal async Task Serve(HttpContext ctx, string? hubName, IReadOnlyDictionary<string, string>? properties, CancellationToken cancellationToken)
    {
        if (!this.server.CheckOrigin(ctx))
            return;

        var hub = this.server.FindHub(hubName, this);
        if (hub == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var accepted = await this.server.Accept(this, hub, hubName ?? hub.Key, ctx, cancellationToken).ConfigureAwait(false);
        if (accepted == null)
            return;

        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, cancellationToken);
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var line = new SseLine(id, hub, ctx.Response, ctx.User, ending.Token);
        this.lines[id] = line;
        try
        {
            // no buffering or compression between the events and the client
            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            await line.Write($"event: {LineEvent}\ndata: {id}\n\n", ending.Token).ConfigureAwait(false);

            var remote = ctx.Connection.Id;
            var connection = new WebSocketPeerConnection(
                remote,
                line,
                this.server.Logger,
                this.server.MaxMessageLength,
                this.server.ServerOptions.MaxQueuedBytes,
                isEncrypted: ctx.Request.IsHttps,
                metrics: this.server.Host.Metrics
            );
            var hostProperties = HubAcceptResult.Merge(accepted.HostProperties, properties is { Count: > 0 } ? new Dictionary<string, string>(properties) : null);
            var session = new PeerHostSession(new AspNetCoreSession(this, this.hubs, this.server, hub, ctx, HubConnection.AspNetCoreSsePrefix), connection, hostProperties);
            this.hubs.Add(session);
            this.server.Logger?.LogDebug("ASP.NET Core SSE session {Id} from {Remote} for {Hub}", session.ConnectionId, remote, hub.Name);
            session.Start();

            var keepAlive = line.KeepAlive(this.server.Options.KeepAliveInterval);
            try
            {
                await connection.Completion.WaitAsync(ending.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            connection.Dispose();
            line.Stop();
            await keepAlive.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested)
        {
            // the client went (or the app ended it) before its line was set up
        }
        finally
        {
            this.lines.TryRemove(new KeyValuePair<string, SseLine>(id, line));
            line.Stop();
        }
    }


    internal async Task Deliver(HttpContext ctx, string? hubName, string? lineId)
    {
        if (this.FindLine(ctx, hubName, lineId) is not { } line)
            return;

        var max = this.server.MaxMessageLength + sizeof(uint);
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = max;
        if (ctx.Request.ContentLength > max)
        {
            ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        byte[]? body;
        try
        {
            body = await ReadBody(ctx.Request.Body, max, ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (BadHttpRequestException)
        {
            body = null;
        }
        if (body == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var frames = HubWebOrigins.ReadFrames(body);
        if (frames == null)
        {
            this.server.Logger?.LogWarning("Closing line {Line}: a POST that isn't length-prefixed frames", line.Id);
            line.HangUp();
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        ctx.Response.StatusCode = line.Deliver(frames) ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
    }


    internal Task HangUp(HttpContext ctx, string? hubName, string? lineId)
    {
        if (this.FindLine(ctx, hubName, lineId) is { } line)
        {
            line.HangUp();
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        return Task.CompletedTask;
    }


    /// <summary>
    /// The line a POST or DELETE names, on the hub its URL names - or the refusal written
    /// </summary>
    SseLine? FindLine(HttpContext ctx, string? hubName, string? id)
    {
        if (!this.server.CheckOrigin(ctx))
            return null;

        var hub = this.server.FindHub(hubName, this);
        SseLine? line = null;
        if (hub != null && id != null && this.lines.TryGetValue(id, out var found) && ReferenceEquals(found.Hub, hub))
            line = found;

        if (line == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return null;
        }
        if (!line.IsUser(ctx.User))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return null;
        }
        return line;
    }


    // null when the body is over the limit
    static async Task<byte[]?> ReadBody(Stream body, int max, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        var over = false;
        int read;
        while (!over && (read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            over = buffer.Length + read > max;
            if (!over)
                buffer.Write(chunk, 0, read);
        }
        return over ? null : buffer.ToArray();
    }


    /// <summary>
    /// One client's line: the event stream it reads (the host's frames, base64, one per event) and the frames its POSTs
    /// bring in, as the message pipe under a <see cref="WebSocketPeerConnection"/>
    /// </summary>
    internal sealed class SseLine(string id, IHubBinding hub, HttpResponse response, ClaimsPrincipal user, CancellationToken requestAborted) : IWebSocketFrames
    {
        readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        readonly CancellationTokenSource stopped = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        readonly SemaphoreSlim writing = new(1, 1);
        readonly string? userName = user.Identity?.IsAuthenticated == true ? user.Identity.Name ?? String.Empty : null;

        public string Id => id;
        public IHubBinding Hub => hub;


        /// <summary>
        /// Whether a request may use this line: any request when it was opened anonymously, otherwise only the same user's
        /// </summary>
        public bool IsUser(ClaimsPrincipal requester)
            => this.userName == null || (requester.Identity?.IsAuthenticated == true && String.Equals(requester.Identity.Name ?? String.Empty, this.userName, StringComparison.Ordinal));


        public bool Deliver(IReadOnlyList<byte[]> frames)
        {
            var all = true;
            foreach (var frame in frames)
                all = this.incoming.Writer.TryWrite(frame) && all;

            return all;
        }


        public void HangUp() => this.incoming.Writer.TryComplete();


        public void Stop()
        {
            this.incoming.Writer.TryComplete();
            try
            {
                this.stopped.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }


        /// <summary>
        /// Writes and flushes one event (or comment), one writer at a time
        /// </summary>
        public async ValueTask Write(string text, CancellationToken cancellationToken)
        {
            await this.writing.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await response.WriteAsync(text, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                this.writing.Release();
            }
        }


        /// <summary>
        /// A comment every <paramref name="interval"/> until the line stops
        /// </summary>
        public async Task KeepAlive(TimeSpan interval)
        {
            try
            {
                while (!this.stopped.IsCancellationRequested)
                {
                    await Task.Delay(interval, this.stopped.Token).ConfigureAwait(false);
                    await this.Write(":\n\n", this.stopped.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // stopped, or the stream is gone - the session sees that itself
            }
        }


        public ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
        {
            if (this.stopped.IsCancellationRequested)
                throw new HubDisconnectedException("The event stream has closed");

            return this.Write($"data: {Convert.ToBase64String(message.Span)}\n\n", cancellationToken);
        }


        public async ValueTask<byte[]?> Receive(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.stopped.Token);
            try
            {
                return await this.incoming.Reader.WaitToReadAsync(linked.Token).ConfigureAwait(false) && this.incoming.Reader.TryRead(out var frame)
                    ? frame
                    : null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // the event stream ended: the client is gone
                return null;
            }
        }


        // the event stream ends when the request that holds it returns - once the connection completes
        public ValueTask Close(CancellationToken cancellationToken)
        {
            this.incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
