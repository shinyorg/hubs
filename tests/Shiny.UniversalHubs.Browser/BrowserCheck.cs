using System.Text;

namespace Shiny.UniversalHubs.Browser;

/// <summary>
/// What the browser check proves, in order: a bad handshake token is refused (ValidateClient), the good one connects,
/// calls and pushes work, the device the host app attached comes back, and revoking the device closes the connection.
/// Each step is posted to <c>/result</c> so the host can tell the test runner.
/// </summary>
public sealed class BrowserCheck(IUniversalHubClient<IBrowserHub> client, HttpClient http)
{
    readonly StringBuilder log = new();
    public string Log => this.log.ToString();


    public async Task<bool> Run()
    {
        try
        {
            var host = HttpHubHost.FromUrl(http.BaseAddress!, "/api/p");

            try
            {
                await client.Connect(host, new HubConnectOptions("intruder", "1.0", new() { ["token"] = "guess" }));
                return await this.Done(false, "a bad token was let in");
            }
            catch (HubException ex)
            {
                this.Step($"bad token refused: {ex.Message}");
            }

            await client.Connect(host, new HubConnectOptions("browser", "1.0", new() { ["token"] = BrowserHubInfo.Token }));
            this.Step($"connected over {client.Transport?.DisplayName}");

            var heard = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Hub.Said += x => heard.TrySetResult(x);

            var echo = await client.Hub.Echo("hello");
            this.Step($"echo: {echo}");
            this.Step($"pushed: {await heard.Task.WaitAsync(TimeSpan.FromSeconds(10))}");
            this.Step($"device: {await client.Hub.Device()}");

            // compressed both ways: the runtime in a browser has its own Deflate
            var wordy = String.Concat(Enumerable.Repeat("said it again; ", 1000));
            var compressed = await client.Hub.Echo(wordy) == wordy;
            this.Step($"compressed echo: {compressed}");

            await client.Hub.RevokeMe();
            for (var i = 0; i < 200 && client.Status != HubClientStatus.Disconnected; i++)
                await Task.Delay(50);
            this.Step($"after revoke: {client.Status}");

            var passed = echo == "hello" && compressed && client.Status == HubClientStatus.Disconnected;
            return await this.Done(passed, passed ? "all steps passed" : "a step failed");
        }
        catch (Exception ex)
        {
            return await this.Done(false, ex.ToString());
        }
    }


    void Step(string text)
    {
        this.log.AppendLine(text);
        Console.WriteLine(text);
    }


    async Task<bool> Done(bool passed, string text)
    {
        this.Step((passed ? "PASS: " : "FAIL: ") + text);
        try
        {
            await http.PostAsync("result", new StringContent(this.Log));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not report: {ex.Message}");
        }
        return passed;
    }
}
