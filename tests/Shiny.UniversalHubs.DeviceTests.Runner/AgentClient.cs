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


    public async Task<ScenarioRunStatus> Status(CancellationToken ct)
        => (await this.http.GetFromJsonAsync(Ext("status"), DeviceTestJsonContext.Default.ScenarioRunStatus, ct))!;


    public Task Cancel(CancellationToken ct) => this.http.PostAsync(Ext("cancel"), new StringContent(""), ct);


    // the agent's HTTP server needs a Content-Length - JsonContent streams chunked, so buffer the body
    static StringContent Body<T>(T value, JsonTypeInfo<T> typeInfo)
        => new(JsonSerializer.Serialize(value, typeInfo), System.Text.Encoding.UTF8, "application/json");

    static string Ext(string path) => DeviceTestConstants.ExtensionRoot.TrimStart('/') + "/" + path;

    public void Dispose() => this.http.Dispose();
}
