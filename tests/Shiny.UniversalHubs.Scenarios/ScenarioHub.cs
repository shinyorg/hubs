using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;

namespace Shiny.UniversalHubs.Scenarios;

/// <summary>
/// The host side of the scenarios
/// </summary>
public class ScenarioHub(ScenarioHostState state, UniversalServerOptions server) : UniversalHub<IScenarioHub>
{
    public override Task OnDisconnectedAsync(HubConnection connection, HubDisconnect disconnect)
    {
        state.OnDisconnected(connection.Client.Name, disconnect);
        return Task.CompletedTask;
    }

    public Task<string> Echo(string value) => Task.FromResult(value);
    public Task<string?> WhoAmI() => Task.FromResult(this.Context.Client.Name);
    public Task<string> HostId() => Task.FromResult(server.HostId);
    public Task Fail(string message) => throw new InvalidOperationException(message);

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

    public Task<HostFileReport> DescribeFile(string fileName) => ScenarioFiles.Describe(state.PathOf(fileName));

    public Task<bool> WaitForTransfer(string fileName, HubTransferDirection direction, int timeoutMs)
        => state.WaitForTransfer(fileName, direction, TimeSpan.FromMilliseconds(timeoutMs));

    public Task<string?> LastDisconnect(string clientName) => Task.FromResult(state.LastDisconnect(clientName));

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


    public ScenarioHostState(UniversalServerOptions server, IUniversalHubHost host, IHubContext<ScenarioHub> hub)
    {
        this.server = server;
        host.FileTransferred += (_, e) => this.Transfer(e.FileName, e.Direction).TrySetResult();
        hub.MediaChannelOpened += (_, e) => _ = Echo(e.Channel);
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


    public void OnDisconnected(string? clientName, HubDisconnect disconnect)
    {
        if (clientName != null)
            this.disconnects[clientName] = $"{disconnect.Reason}:{disconnect.Description}";
    }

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
