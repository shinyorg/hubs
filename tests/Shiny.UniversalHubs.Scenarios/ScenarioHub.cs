using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;

namespace Shiny.UniversalHubs.Scenarios;

/// <summary>
/// The host side of the scenarios
/// </summary>
public class ScenarioHub(ScenarioHostState state, UniversalServerOptions server, IUniversalHubHost host) : UniversalHub<IScenarioHub>
{
    public override Task OnConnectedAsync(HubConnection connection)
    {
        state.OnConnected(connection);
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(HubConnection connection, HubDisconnect disconnect)
    {
        state.OnDisconnected(connection, disconnect);
        return Task.CompletedTask;
    }

    public Task<string> Echo(string value) => Task.FromResult(value);

    public Task<DeviceReport> MyDevice() => Task.FromResult(this.Context.Device is { } device
        ? new DeviceReport(true, device.IsPaired, host.ConnectionsOf(device).Select(x => x.Hub).Order(StringComparer.Ordinal).ToArray())
        : new DeviceReport(false, false, []));
    public Task<string?> WhoAmI() => Task.FromResult(this.Context.Client.Name);
    public Task<string> HostId() => Task.FromResult(server.HostId);
    public Task<string?> AcceptedBy() => Task.FromResult(this.Connection.HostProperties.GetValueOrDefault(ScenarioHostExtensions.AcceptedBy));
    public Task Fail(string message) => throw new HubException(message);

    public void Note(int number)
    {
        lock (this.Context.Items)
        {
            if (!this.Context.Items.TryGetValue("notes", out var notes))
                this.Context.Items["notes"] = notes = new List<int>();
            ((List<int>)notes!).Add(number);
        }
    }

    public Task<int[]> Notes()
    {
        lock (this.Context.Items)
            return Task.FromResult(this.Context.Items.TryGetValue("notes", out var notes) ? ((List<int>)notes!).ToArray() : []);
    }

    public async Task PushPositions(int count)
    {
        for (var i = 1; i <= count; i++)
        {
            await this.Clients.Caller.Position("a", i);
            await this.Clients.Caller.Position("b", -i);
        }
    }

    public async Task PushSequence(int count)
    {
        for (var i = 0; i < count; i++)
            await this.Clients.Caller.Numbered(i);
    }

    public async IAsyncEnumerable<int> Count(int to, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var i = 1; i <= to; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return i;
        }
    }

    public async Task<HostFileReport> CreateFile(string fileName, long size)
    {
        var path = state.PathOf(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await ScenarioFiles.WriteRandom(path, size).ConfigureAwait(false);
        return await ScenarioFiles.Describe(path).ConfigureAwait(false);
    }

    public async Task<HostFileReport> TakeFile(HubFile file)
    {
        await using var reading = file.OpenRead();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[16 * 1024];
        long total = 0;
        int read;
        while ((read = await reading.ReadAsync(buffer, this.Context.ConnectionAborted)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            total += read;
        }
        return new HostFileReport(true, total, Convert.ToHexString(hash.GetHashAndReset()));
    }

    public Task<HubFile> GiveFile(int size)
    {
        var content = RandomNumberGenerator.GetBytes(size);
        return Task.FromResult(HubFile.FromStream(
            new MemoryStream(content),
            "given.bin",
            properties: new Dictionary<string, string> { ["sha256"] = Convert.ToHexString(SHA256.HashData(content)) }
        ));
    }

    public async Task<long> Sum(IAsyncEnumerable<int> numbers)
    {
        long sum = 0;
        await foreach (var number in numbers)
            sum += number;
        return sum;
    }

    public Task<HubMedia> OpenEcho()
    {
        var media = new HubMedia(HubMediaMode.Reliable);
        _ = media.RelayTo(media);
        return Task.FromResult(media);
    }

    public Task<HostFileReport> DescribeFile(string fileName) => ScenarioFiles.Describe(state.PathOf(fileName));

    public Task<bool> WaitForTransfer(string fileName, HubTransferDirection direction, int timeoutMs)
        => state.WaitForTransfer(fileName, direction, TimeSpan.FromMilliseconds(timeoutMs));

    public Task<string?> LastDisconnect(string clientName) => Task.FromResult(state.LastDisconnect(clientName));

    public async Task<string> AskMe(string question, int pushesFirst)
    {
        for (var i = 0; i < pushesFirst; i++)
            await this.Clients.Caller.Numbered(i);

        try
        {
            return await this.Clients.Caller.Question(question);
        }
        catch (HubRemoteException ex)
        {
            return "failed:" + ex.Message;
        }
    }

    public Task Kick(string reason)
    {
        this.Context.Abort(reason);
        return Task.CompletedTask;
    }
}


/// <summary>
/// What the scenario host saw - transfers finishing, clients leaving - and the media echo: every packet a client sends
/// on its media channel comes straight back. Resolve it once at startup (<see cref="ScenarioHostExtensions.StartScenarioHost"/>)
/// so it is listening before the first client arrives.
/// </summary>
public sealed class ScenarioHostState
{
    readonly UniversalServerOptions server;
    readonly ConcurrentDictionary<string, TaskCompletionSource> transfers = new();
    readonly ConcurrentDictionary<string, string> disconnects = new();
    readonly ConcurrentDictionary<string, string> clients = new();
    readonly ConcurrentDictionary<string, int> progress = new();
    string? activity;


    public ScenarioHostState(UniversalServerOptions server, IUniversalHubHost host, IHubContext<ScenarioHub> hub)
    {
        this.server = server;
        host.FileTransferred += (_, e) =>
        {
            this.Transfer(e.FileName, e.Direction).TrySetResult();
            this.progress.TryRemove($"{e.Direction}:{e.FileName}", out int _);
            this.Activity($"{e.Client?.Name ?? e.PeerIdentifier}: {Verb(e.Direction)} {e.FileName} done ({e.BytesTransferred / 1024} KB in {e.Elapsed.TotalSeconds:0.0}s)");
        };
        host.FileTransferProgress += (_, e) => this.OnProgress(e);
        hub.MediaChannelOpened += (_, e) =>
        {
            this.Activity("media channel opened - echoing");
            _ = Echo(e.Channel);
        };
    }


    /// <summary>
    /// Raised when <see cref="Clients"/> or <see cref="LastActivity"/> change - for a screen showing what the host is doing
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// The clients connected now, as "name over transport"
    /// </summary>
    public IReadOnlyList<string> Clients => this.clients.Values.Order().ToList();

    /// <summary>
    /// The last thing the host saw, timestamped
    /// </summary>
    public string? LastActivity => Volatile.Read(ref this.activity);


    public void OnConnected(HubConnection connection)
    {
        var who = $"{connection.Client.Name ?? connection.Id} over {TransportName(connection)}";
        this.clients[connection.Id] = who;
        this.Activity($"{who} connected");
    }


    public string FilesDirectory => this.server.FileTransfers?.RootDirectory
        ?? throw new InvalidOperationException("The scenario host needs file transfers enabled");

    public string PathOf(string fileName) => Path.Combine(this.FilesDirectory, Path.GetFileName(fileName));


    public async Task<bool> WaitForTransfer(string fileName, HubTransferDirection direction, TimeSpan timeout)
    {
        try
        {
            await this.Transfer(fileName, direction).Task.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }


    public void OnDisconnected(HubConnection connection, HubDisconnect disconnect)
    {
        if (connection.Client.Name is { } clientName)
            this.disconnects[clientName] = $"{disconnect.Reason}:{disconnect.Description}";

        this.clients.TryRemove(connection.Id, out _);
        this.Activity($"{connection.Client.Name ?? connection.Id} left ({disconnect.Reason})");
    }


    void OnProgress(HubFileProgressEventArgs e)
    {
        // one report per whole percent per file - progress fires per chunk
        var percent = (int)Math.Floor((e.Progress.Fraction ?? 0) * 100);
        var key = $"{e.Direction}:{e.FileName}";
        var previous = this.progress.GetOrAdd(key, -1);
        if (previous != percent && this.progress.TryUpdate(key, percent, previous))
            this.Activity($"{e.Client?.Name ?? e.PeerIdentifier}: {Verb(e.Direction)} {e.FileName} {percent}%");
    }


    void Activity(string what)
    {
        Volatile.Write(ref this.activity, $"{DateTimeOffset.Now:HH:mm:ss} {what}");
        this.Changed?.Invoke();
    }

    static string Verb(HubTransferDirection direction) => direction == HubTransferDirection.Upload ? "upload" : "download";

    static string TransportName(HubConnection connection)
        => connection.Transport?.GetType().Name.Replace("HostTransport", "") ?? "an external link";

    public string? LastDisconnect(string clientName) => this.disconnects.TryGetValue(clientName, out var how) ? how : null;


    TaskCompletionSource Transfer(string fileName, HubTransferDirection direction)
        => this.transfers.GetOrAdd($"{direction}:{fileName}", _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));


    static async Task Echo(IHubMediaChannel channel)
    {
        try
        {
            await foreach (var packet in channel.Receive(CancellationToken.None).ConfigureAwait(false))
                await channel.Send(packet, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // the channel closed under us - nothing to echo to
        }
    }
}


public static class ScenarioHostExtensions
{
    /// <summary>
    /// The scenario host's own services. Call beside AddUniversalServer, whose builder adds the hub itself:
    /// <c>.AddHub&lt;ScenarioHub&gt;(ScenarioConstants.HubName, ...)</c> with file transfers and media channels enabled.
    /// </summary>
    public static IServiceCollection AddScenarioHost(this IServiceCollection services)
    {
        ScenarioConstants.RegisterJson();
        services.AddSingleton<ScenarioHostState>();
        return services;
    }

    /// <summary>
    /// Creates the scenario host's listeners - call once the container is built, before starting the host
    /// </summary>
    public static ScenarioHostState StartScenarioHost(this IServiceProvider services)
        => services.GetRequiredService<ScenarioHostState>();

    /// <summary>
    /// The host property the scenario acceptor attaches: the transport it accepted the client on
    /// </summary>
    public const string AcceptedBy = "accepted-by";

    /// <summary>
    /// The scenario host's acceptor (server.Accept): lets everyone in, as "accepted-by" = the transport it was asked on -
    /// so <c>Accept.HostProperties</c> proves each transport's native accept point ran (the Multipeer invitation handler,
    /// Nearby's verification, the BLE handshake, the HTTP request) and its identity reached the hub
    /// </summary>
    public static UniversalServerBuilder AcceptForScenarios(this UniversalServerBuilder server) => server.Accept((ctx, _) =>
        ValueTask.FromResult(HubAcceptResult.Accept(new Dictionary<string, string> { [AcceptedBy] = ctx.Transport.DisplayName }))
    );

    /// <summary>
    /// The server settings the scenarios need: file transfers into <paramref name="filesDirectory"/> (large enough for
    /// the biggest scenario) and media channels
    /// </summary>
    public static void ConfigureForScenarios(this UniversalServerOptions options, string filesDirectory)
    {
        options.EnableFileTransfers(filesDirectory, ft => ft.MaxUploadSize = ScenarioConstants.MaxUploadSize);
        options.EnableMediaChannels(maxPacketSize: ScenarioConstants.MaxMediaPacketSize);
    }
}


public static class ScenarioFiles
{
    public static async Task WriteRandom(string path, long size)
    {
        var buffer = new byte[64 * 1024];
        await using var file = File.Create(path);
        var remaining = size;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(buffer.Length, remaining);
            Random.Shared.NextBytes(buffer.AsSpan(0, chunk));
            await file.WriteAsync(buffer.AsMemory(0, chunk)).ConfigureAwait(false);
            remaining -= chunk;
        }
    }


    public static async Task<HostFileReport> Describe(string path)
    {
        if (!File.Exists(path))
            return new HostFileReport(false, 0, null);

        await using var file = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(file).ConfigureAwait(false);
        return new HostFileReport(true, file.Length, Convert.ToHexString(hash));
    }
}
