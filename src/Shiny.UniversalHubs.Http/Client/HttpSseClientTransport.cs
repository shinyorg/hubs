using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shiny.Net.HttpServer.Discovery;

namespace Shiny.UniversalHubs;

/// <summary>
/// A hub client's HTTP side without WebSockets: browses mDNS for hosts listing the hub under <c>sse=</c>, and connects to
/// its event stream (Server-Sent Events down, POSTs up) - through proxies that strip WebSocket upgrades. Added with
/// <c>o.UseHttpSse(...)</c>, or after the WebSocket with <c>o.UseHttp(..., h =&gt; h.FallbackToServerSentEvents = true)</c>.
/// </summary>
public sealed class HttpSseClientTransport : IHubClientTransport
{
    readonly HttpClientTransportOptions options;
    readonly ILogger? logger;
    readonly HttpHubDialer dialer;
    readonly HubMetrics metrics;


    internal HttpSseClientTransport(HttpClientTransportOptions options, Func<IHttpServerLocator?> locator, ILoggerFactory? loggerFactory, IServiceProvider? services = null)
    {
        this.options = options;
        this.logger = loggerFactory?.CreateLogger<HttpSseClientTransport>();
        this.metrics = HubMetrics.From(services);
        this.dialer = new HttpHubDialer(this.DisplayName, UniversalHubProtocol.TxtSse, options, new(locator), loggerFactory, services, this.logger, this.Open);
    }


    public string DisplayName => "HTTP (SSE)";
    public bool IsSupported => true;

    public IObservable<HubHostSighting> Discover(HubClientContext client) => this.dialer.Discover(client);

    public Task Connect(HubClientContext client, HubHostInfo host, CancellationToken cancellationToken) => this.dialer.Connect(client, host, cancellationToken);


    async Task<IPeerConnection> Open(Uri hubUri, int maxMessageSize, CancellationToken cancellationToken)
    {
        var uri = new Uri(hubUri.ToString().TrimEnd('/') + "/sse");
        var frames = await SseClientFrames.Open(uri, this.options.MessageHandlerFactory, maxMessageSize, this.logger, cancellationToken).ConfigureAwait(false);
        // the host's heartbeat comments keep proxies from closing the stream; whether it is still there is the peer link's to tell
        return new WebSocketPeerConnection(uri.Authority, frames, this.logger, maxMessageSize: maxMessageSize, isEncrypted: HttpHubDialer.IsPrivate(uri), metrics: this.metrics, liveness: this.options.Liveness);
    }
}


/// <summary>
/// The client's line to a hub without WebSockets, as the message pipe under a <see cref="WebSocketPeerConnection"/>: frames
/// arrive as the event stream's events (base64), and go out as POSTs - one at a time, in order, each carrying whatever is
/// queued (a big-endian u32 length before each frame)
/// </summary>
internal sealed class SseClientFrames : IWebSocketFrames
{
    /// <summary>
    /// How much a POST carries before the rest waits for the next one - a frame bigger than this goes alone
    /// </summary>
    internal const int BatchSize = 64 * 1024;

    /// <summary>
    /// How much may be queued and not yet posted before a send waits
    /// </summary>
    internal const int HighWater = 256 * 1024;

    readonly HttpClient http;
    readonly HttpResponseMessage response;
    readonly TextReader reader;
    readonly Uri lineUri;
    readonly int maxMessageSize;
    readonly ILogger? logger;
    readonly Channel<byte[]> outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    readonly CancellationTokenSource stopping = new();
    readonly object roomGate = new();
    readonly Task pump;
    TaskCompletionSource room = new(TaskCreationOptions.RunContinuationsAsynchronously);
    long queued;
    volatile Exception? failure;


    SseClientFrames(HttpClient http, HttpResponseMessage response, TextReader reader, Uri lineUri, int maxMessageSize, ILogger? logger)
    {
        this.http = http;
        this.response = response;
        this.reader = reader;
        this.lineUri = lineUri;
        this.maxMessageSize = maxMessageSize;
        this.logger = logger;
        this.pump = Task.Run(this.Pump);
    }


    internal Uri LineUri => this.lineUri;


    /// <summary>
    /// Opens the event stream and reads its line id - the first event
    /// </summary>
    public static async Task<SseClientFrames> Open(Uri uri, Func<HttpMessageHandler>? handlerFactory, int maxMessageSize, ILogger? logger, CancellationToken cancellationToken)
    {
        var http = handlerFactory is { } factory ? new HttpClient(factory()) : new HttpClient();
        http.Timeout = Timeout.InfiniteTimeSpan;
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HubException($"Could not connect to {uri}: {(int)response.StatusCode} {response.ReasonPhrase}");
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
                throw new HubException($"Could not connect to {uri}: it answered with {response.Content.Headers.ContentType?.MediaType ?? "no content type"}, not an event stream");

            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var reader = new LineReader(new StreamReader(body, Encoding.UTF8), maxMessageSize);
            var first = await ReadEvent(reader, maxMessageSize, cancellationToken).ConfigureAwait(false);
            if (first is not { Name: HttpSseHostTransport.LineEvent } || String.IsNullOrWhiteSpace(first.Data))
                throw new HubException($"Could not connect to {uri}: the event stream didn't start with its line");

            return new SseClientFrames(http, response, reader, new Uri($"{uri.ToString().TrimEnd('/')}/{Uri.EscapeDataString(first.Data)}"), maxMessageSize, logger);
        }
        catch (Exception ex)
        {
            response?.Dispose();
            http.Dispose();
            throw ex is HubException ? ex : new HubException($"Could not connect to {uri}: {ex.Message}", ex);
        }
    }


    public async ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        while (Interlocked.Read(ref this.queued) > HighWater && this.failure == null)
        {
            Task wait;
            lock (this.roomGate)
            {
                if (this.room.Task.IsCompleted)
                    this.room = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = this.room.Task;
            }
            if (Interlocked.Read(ref this.queued) > HighWater && this.failure == null)
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (this.failure != null)
            throw new HubDisconnectedException("The connection has closed");

        var frame = message.ToArray();
        Interlocked.Add(ref this.queued, frame.Length);
        if (!this.outgoing.Writer.TryWrite(frame))
            throw new HubDisconnectedException("The connection has closed");
    }


    public async ValueTask<byte[]?> Receive(CancellationToken cancellationToken)
    {
        while (true)
        {
            var e = await ReadEvent(this.reader, this.maxMessageSize, cancellationToken).ConfigureAwait(false);
            if (e == null)
                return null;

            // a default (message) event is a frame; anything else isn't part of this version of the wire
            if (e.Name == null && e.Data.Length > 0)
                return Convert.FromBase64String(e.Data);
        }
    }


    public async ValueTask Close(CancellationToken cancellationToken)
    {
        this.outgoing.Writer.TryComplete();
        try
        {
            // what was queued before the close still goes out - the goodbye above all
            await this.pump.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (this.failure == null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, this.lineUri);
                using var hungUp = await this.http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Could not hang up {Line}", this.lineUri);
        }
        finally
        {
            this.stopping.Cancel();
            this.reader.Dispose();
            this.response.Dispose();
            this.http.Dispose();
        }
    }


    async Task Pump()
    {
        byte[]? carried = null;
        try
        {
            while (carried != null || await this.outgoing.Reader.WaitToReadAsync(this.stopping.Token).ConfigureAwait(false))
            {
                using var body = new MemoryStream();
                var frames = 0L;
                var next = carried;
                carried = null;
                if (next == null)
                    this.outgoing.Reader.TryRead(out next);

                while (next != null)
                {
                    if (body.Length > 0 && body.Length + sizeof(uint) + next.Length > BatchSize)
                    {
                        carried = next;
                        next = null;
                    }
                    else
                    {
                        Span<byte> length = stackalloc byte[sizeof(uint)];
                        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)next.Length);
                        body.Write(length);
                        body.Write(next);
                        frames += next.Length;
                        next = this.outgoing.Reader.TryRead(out var more) ? more : null;
                    }
                }

                if (body.Length > 0)
                {
                    await this.Post(body.ToArray()).ConfigureAwait(false);
                    this.Drained(frames);
                }
            }
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                this.logger?.LogDebug(ex, "Posting to {Line} stopped", this.lineUri);

            this.failure = ex;
            this.outgoing.Writer.TryComplete();
            lock (this.roomGate)
                this.room.TrySetResult();

            // the event stream goes too, so the connection sees the line is gone
            this.response.Dispose();
        }
    }


    async Task Post(byte[] body)
    {
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(HttpSseHostTransport.ContentType);
        using var posted = await this.http.PostAsync(this.lineUri, content, this.stopping.Token).ConfigureAwait(false);
        if (!posted.IsSuccessStatusCode)
            throw new HubException($"{this.lineUri} refused a POST: {(int)posted.StatusCode} {posted.ReasonPhrase}");
    }


    void Drained(long bytes)
    {
        if (Interlocked.Add(ref this.queued, -bytes) > HighWater)
            return;

        lock (this.roomGate)
            this.room.TrySetResult();
    }


    internal sealed record SseEvent(string? Name, string Data);

    // base64 of the largest frame, with room for the field names
    static int MaxData(int maxMessageSize) => (maxMessageSize + 2) / 3 * 4 + 64;


    /// <summary>
    /// Lines from a host, none longer than one that carries the largest frame. A StreamReader's own ReadLine takes in whatever
    /// comes until the line ends, and a host could send one that never does.
    /// </summary>
    internal sealed class LineReader(TextReader inner, int maxMessageSize) : TextReader
    {
        readonly int max = MaxData(maxMessageSize);
        readonly char[] buffer = new char[4096];
        readonly StringBuilder line = new();
        int at;
        int length;
        bool afterReturn;


        /// <summary>
        /// The next line - null at the end of the stream, where a line that was cut off is lost
        /// </summary>
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                if (this.at == this.length)
                {
                    this.at = 0;
                    this.length = await inner.ReadAsync(this.buffer, cancellationToken).ConfigureAwait(false);
                    if (this.length == 0)
                        return null;
                }

                // a line ends with \r, \n or both, which may come apart
                if (this.afterReturn && this.buffer[this.at] == '\n')
                    this.at++;
                this.afterReturn = false;

                var rest = this.buffer.AsSpan(this.at, this.length - this.at);
                var end = rest.IndexOfAny('\r', '\n');
                var part = end < 0 ? rest : rest[..end];
                if (this.line.Length + part.Length > this.max)
                    throw new HubProtocolException($"The host sent a line over {this.max} characters");

                this.line.Append(part);
                this.at += part.Length;
                if (end >= 0)
                {
                    this.afterReturn = this.buffer[this.at++] == '\r';
                    var whole = this.line.ToString();
                    this.line.Clear();
                    return whole;
                }
            }
        }


        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }


    /// <summary>
    /// The next event - null at the end of the stream. Comments and fields other than event and data are skipped; data
    /// longer than a frame can be (in base64) ends the stream.
    /// </summary>
    internal static async Task<SseEvent?> ReadEvent(TextReader reader, int maxMessageSize, CancellationToken cancellationToken)
    {
        var maxData = MaxData(maxMessageSize);
        string? name = null;
        StringBuilder? data = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line == null)
                return null;

            if (line.Length == 0)
            {
                if (data != null || name != null)
                    return new SseEvent(name, data?.ToString() ?? String.Empty);
            }
            else if (line[0] != ':')
            {
                var colon = line.IndexOf(':');
                var field = colon < 0 ? line : line[..colon];
                var value = colon < 0 ? String.Empty : line[(colon + 1)..];
                if (value.StartsWith(' '))
                    value = value[1..];

                if (field == "event")
                {
                    name = value;
                }
                else if (field == "data")
                {
                    data = data == null ? new StringBuilder(value) : data.Append('\n').Append(value);
                    if (data.Length > maxData)
                        throw new HubProtocolException($"The host sent an event over {maxMessageSize} bytes");
                }
            }
        }
    }
}
