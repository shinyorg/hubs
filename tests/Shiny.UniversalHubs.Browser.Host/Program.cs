using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.StaticFiles;
using Shiny.UniversalHubs;
using Shiny.UniversalHubs.Browser;

// usage: Shiny.UniversalHubs.Browser.Host <published wwwroot> [browser executable]
if (args.Length < 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("usage: Shiny.UniversalHubs.Browser.Host <published wwwroot> [browser executable]");
    return 2;
}
Json.AddContext(BrowserJsonContext.Default);

// the app's container: the hubs, HTTP only, and no HttpServer of the transport's own
var hubServices = new ServiceCollection()
    .AddLogging(x => x.AddConsole().SetMinimumLevel(LogLevel.Information))
    .AddUniversalServer(server => server
        .Configure(o => o.GetUserId = c => c.HostProperties.GetValueOrDefault("device"))
        .Http(o => o.ExternalServer = true)
        .AddHub<BrowserHub>(BrowserHubInfo.HubName, h => h
            .ValidateClient(info => info.Properties?.GetValueOrDefault("token") == BrowserHubInfo.Token ? null : "Bad token")
            .UseHttp()
            .Compress<HttpHostTransport>()
        )
    )
    .BuildServiceProvider();
await hubServices.GetRequiredService<IUniversalHubHost>().Start();
var hubs = hubServices.GetRequiredService<HttpHostTransport>();

// the app's own server: its port, its static files, its checks
var builder = HttpServer.CreateBuilder();
builder.Options.Address = IPAddress.Loopback;
builder.Options.Port = 0;
var app = builder.Build();
var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

app.MapRoute(HttpMethods.Get, "/api/p/{hub}", async ctx =>
{
    // a WebSocket from another site is refused before the hub sees it
    var origin = ctx.Request.Headers["Origin"].ToString();
    var expected = $"http://{ctx.Request.Host}";
    if (!origin.Equals(expected, StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    // what the app knows about the client (here: a device id it made up), for the hub to trust
    await hubs.AcceptAsync(ctx, ctx.Request.RouteValues["hub"]!.ToString()!, new Dictionary<string, string> { ["device"] = "browser-1" });
}, new DisableRequestTimeoutAttribute());

app.MapRoute(HttpMethods.Post, "/result", async ctx =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    result.TrySetResult(await reader.ReadToEndAsync());
    ctx.Response.StatusCode = StatusCodes.Status204NoContent;
});
app.UseBlazorWebAssembly(Path.GetFullPath(args[0]));

await app.StartAsync();
var url = app.ListenUrls[0].TrimEnd('/') + "/";
Console.WriteLine($"Browser check served at {url}");

Process? browser = null;
var profile = Path.Combine(Path.GetTempPath(), "uh-browser-check-" + Guid.NewGuid().ToString("N"));
if (args.Length > 1)
{
    browser = Process.Start(new ProcessStartInfo(args[1])
    {
        ArgumentList = { "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check", $"--user-data-dir={profile}", url },
        RedirectStandardError = true,
        RedirectStandardOutput = true
    });
}

int exitCode;
try
{
    var report = await result.Task.WaitAsync(TimeSpan.FromSeconds(args.Length > 1 ? 120 : 600));
    Console.WriteLine(report);
    exitCode = report.Contains("PASS: ", StringComparison.Ordinal) ? 0 : 1;
}
catch (TimeoutException)
{
    Console.Error.WriteLine("FAIL: the page never reported");
    exitCode = 1;
}
finally
{
    if (browser is { HasExited: false })
        browser.Kill(true);
    await app.StopAsync();
    await hubServices.DisposeAsync();
    try
    {
        Directory.Delete(profile, true);
    }
    catch
    {
        // the browser may still hold it
    }
}
return exitCode;


public class BrowserHub(IHubContext<BrowserHub> context) : UniversalHub<IBrowserHub>
{
    public async Task<string> Echo(string text)
    {
        await this.Clients.Caller.Said($"pushed {text}");
        return text;
    }

    public Task<string?> Device() => Task.FromResult(this.Connection.HostProperties.GetValueOrDefault("device"));

    public Task RevokeMe()
    {
        var device = this.Connection.HostProperties.GetValueOrDefault("device");
        _ = Task.Run(async () =>
        {
            await Task.Delay(200);
            await context.Disconnect(c => c.HostProperties.GetValueOrDefault("device") == device, "revoked");
        });
        return Task.CompletedTask;
    }
}
