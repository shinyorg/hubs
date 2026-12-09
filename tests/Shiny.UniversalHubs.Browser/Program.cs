using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Shiny.UniversalHubs;
using Shiny.UniversalHubs.Browser;

Json.AddContext(BrowserJsonContext.Default);

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// HTTP only, by URL: no mDNS (a browser has no UDP), no handler factory - the browser's own WebSocket
builder.Services.AddUniversalHubClient<IBrowserHub>(BrowserHubInfo.HubName, o => o.UseHttp());
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<BrowserCheck>();

await builder.Build().RunAsync();
