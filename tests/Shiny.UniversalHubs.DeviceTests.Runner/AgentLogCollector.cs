namespace Shiny.UniversalHubs.DeviceTests.Runner;

/// <summary>
/// Copies an app's own log (the agent's /log) into the device's log file, for a device whose console the runner can't
/// stream (the iPhone). Called after the app is reached, after every cell and at the end, so a failed cell's log is on
/// disk even if the device stops answering later.
/// </summary>
public sealed class AgentLogCollector
{
    readonly AgentClient agent;
    readonly string file;
    long next;


    public AgentLogCollector(AgentClient agent)
    {
        this.agent = agent;
        this.file = agent.Device.LogFile;
        Directory.CreateDirectory(Path.GetDirectoryName(this.file)!);
        File.WriteAllText(this.file, "");   // one run per log - never a stale one from an earlier run
    }


    public async Task Collect(CancellationToken ct)
    {
        try
        {
            var log = await this.agent.Log(this.next, ct);
            var lines = log.Dropped > 0
                ? [$"[... {log.Dropped} lines dropped - the app's buffer filled before they were fetched ...]", .. log.Lines]
                : log.Lines;

            await File.AppendAllLinesAsync(this.file, lines, ct);
            this.next = log.Next;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            await File.AppendAllLinesAsync(this.file, [$"[... the runner couldn't fetch the log at {DateTimeOffset.Now:HH:mm:ss}: {ex.Message} ...]"], ct);
        }
    }
}
