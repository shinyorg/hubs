using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.DevFlow.Agent.Core;
using Shiny.UniversalHubs.Scenarios;

namespace Shiny.UniversalHubs.DeviceTests;

/// <summary>
/// The runner's handle on this device, through the DevFlow agent - routes under
/// /api/v1/ext/org.shiny.universalhubs.devicetests. The same routes work from `maui devflow extensions call`.
/// </summary>
public static class DevFlowScenarioExtension
{
    public static void Register(AgentOptions options)
    {
        var ext = options.RegisterExtension(
            DeviceTestConstants.ExtensionNamespace,
            "Shiny.UniversalHubs device tests - this device hosts the scenario hub and runs scenarios against another's",
            1,
            ["tests", "hubs"]
        );

        ext.MapTool("info", "This device's platform, HostId, name and the state of each transport", "GET", "/info",
            async _ => Json(await Get<DeviceTestState>().GetInfo().ConfigureAwait(false), DeviceTestJsonContext.Default.DeviceInfo));

        ext.MapTool("scenarios", "Every scenario name", "GET", "/scenarios",
            _ => Task.FromResult(Json(ScenarioCatalog.All.Select(x => x.Name).ToList(), DeviceTestJsonContext.Default.ListString)));

        ext.MapTool("run", "Run scenarios as the client. Body: { transport, targetHostId?, targetName?, filter?, patience? }", "POST", "/run",
            req =>
            {
                var request = String.IsNullOrWhiteSpace(req.Body) ? null : JsonSerializer.Deserialize(req.Body, DeviceTestJsonContext.Default.ScenarioRunRequest);
                if (request == null)
                    return Task.FromResult(HttpResponse.Error("transport is required", 400));

                try
                {
                    return Task.FromResult(Json(Get<ScenarioDriver>().Start(request), DeviceTestJsonContext.Default.ScenarioRunStarted));
                }
                catch (InvalidOperationException ex)
                {
                    return Task.FromResult(HttpResponse.Error(ex.Message, 409));
                }
                catch (ArgumentException ex)
                {
                    return Task.FromResult(HttpResponse.Error(ex.Message, 400));
                }
            });

        ext.MapTool("status", "The current (or last) run, with every result so far", "GET", "/status",
            _ => Task.FromResult(Json(Get<ScenarioDriver>().Status, DeviceTestJsonContext.Default.ScenarioRunStatus)));

        ext.MapTool("log", "This app's own log from line ?since=n on (0 for everything it still holds)", "GET", "/log",
            req =>
            {
                var since = req.QueryParams.TryGetValue("since", out var value) && long.TryParse(value, out var n) ? n : 0;
                return Task.FromResult(Json(Get<DeviceLogBuffer>().Since(since), DeviceTestJsonContext.Default.DeviceLog));
            });

        ext.MapTool("cancel", "Cancel the current run", "POST", "/cancel",
            _ =>
            {
                Get<ScenarioDriver>().Cancel();
                return Task.FromResult(HttpResponse.Ok("cancelled"));
            });
    }


    static T Get<T>() where T : notnull
        => (IPlatformApplication.Current?.Services ?? throw new InvalidOperationException("The app has not finished starting")).GetRequiredService<T>();


    static HttpResponse Json<T>(T value, JsonTypeInfo<T> typeInfo) => new()
    {
        StatusCode = 200,
        ContentType = "application/json",
        Body = JsonSerializer.Serialize(value, typeInfo)
    };
}
