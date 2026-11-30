using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Shiny.UniversalHubs.DeviceTests.Runner;

/// <summary>
/// One app's DevFlow agent - the org.shiny.universalhubs.devicetests extension routes
/// </summary>
public sealed class AgentClient(TargetDevice device) : IDisposable
{
    readonly HttpClient http = new()
    {
        BaseAddress = new Uri(device.AgentUrl!.TrimEnd('/') + "/"),
        // /info waits for the app's transports to start (up to 30s each, side by side)
        Timeout = TimeSpan.FromSeconds(90)
    };

    public TargetDevice Device => device;


    public async Task<DeviceInfo> WaitForApp(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        Exception? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                return await this.Info(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                last = ex;
                await Task.Delay(1000, ct);
            }
        }
        throw new TimeoutException($"The app on {device} didn't answer at {device.AgentUrl} within {timeout.TotalSeconds:0}s - is it running? ({last?.Message})");
    }


    public async Task<DeviceInfo> Info(CancellationToken ct)
        => (await this.http.GetFromJsonAsync(Ext("info"), DeviceTestJsonContext.Default.DeviceInfo, ct))!;


    public async Task<ScenarioRunStarted> Run(ScenarioRunRequest request, CancellationToken ct)
    {
        var response = await this.http.PostAsync(Ext("run"), Body(request, DeviceTestJsonContext.Default.ScenarioRunRequest), ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{device} refused the run: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}");

        return (await response.Content.ReadFromJsonAsync(DeviceTestJsonContext.Default.ScenarioRunStarted, ct))!;
    }


    /// <summary>
    /// How long a run's device may go without answering a status poll before the runner gives the cell up
    /// </summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(2);

    // a status answer is immediate - a poll that takes longer is a missed poll, not one to wait 90s on
    static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(15);


    public async Task<ScenarioRunStatus> Status(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(StatusTimeout);
        return (await this.http.GetFromJsonAsync(Ext("status"), DeviceTestJsonContext.Default.ScenarioRunStatus, cts.Token))!;
    }


    public async Task<DeviceLog> Log(long since, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(StatusTimeout);
        return (await this.http.GetFromJsonAsync($"{Ext("log")}?since={since}", DeviceTestJsonContext.Default.DeviceLog, cts.Token))!;
    }


    public Task Cancel(CancellationToken ct) => this.http.PostAsync(Ext("cancel"), new StringContent(""), ct);


    /// <summary>
    /// Cancels the device's run if it can still be reached - best effort, for a run the runner has given up on
    /// </summary>
    public async Task TryCancel()
    {
        try
        {
            using var cts = new CancellationTokenSource(StatusTimeout);
            await this.Cancel(cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // the device is unreachable - its run carries on until it finishes or the app restarts
        }
    }


    // the agent's HTTP server needs a Content-Length - JsonContent streams chunked, so buffer the body
    static StringContent Body<T>(T value, JsonTypeInfo<T> typeInfo)
        => new(JsonSerializer.Serialize(value, typeInfo), System.Text.Encoding.UTF8, "application/json");

    static string Ext(string path) => DeviceTestConstants.ExtensionRoot.TrimStart('/') + "/" + path;

    public void Dispose() => this.http.Dispose();
}
