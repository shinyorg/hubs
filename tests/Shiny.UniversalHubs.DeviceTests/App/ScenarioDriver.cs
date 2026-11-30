using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Scenarios;

namespace Shiny.UniversalHubs.DeviceTests;

/// <summary>
/// Runs scenarios on this device as the client, against another device's host, one run at a time. The runner starts a
/// run and polls its status.
/// </summary>
public sealed class ScenarioDriver(
    IUniversalHubClient<IScenarioHub> client,
    IUniversalHubClient<IScenarioSideHub> sideClient,
    UniversalServerOptions server,
    DeviceTestState state,
    ILogger<ScenarioDriver> logger
)
{
    readonly object sync = new();
    ScenarioRunStatus status = new(null, false, 0, null, []);
    CancellationTokenSource? cts;


    public ScenarioRunStatus Status
    {
        get
        {
            lock (this.sync)
                return this.status with { Results = this.status.Results.ToList() };
        }
    }

    public event Action? Changed;


    public ScenarioRunStarted Start(ScenarioRunRequest request)
    {
        var scenarios = ScenarioCatalog.Filter(request.Filter);
        var transport = DeviceTransports.ClientType(request.Transport);
        var runId = Guid.NewGuid().ToString("N");

        lock (this.sync)
        {
            if (this.status.Running)
                throw new InvalidOperationException($"Run {this.status.RunId} is still going");

            this.status = new ScenarioRunStatus(runId, true, scenarios.Count, null, []);
            this.cts = new CancellationTokenSource();
        }

        var token = this.cts.Token;
        _ = Task.Run(() => this.Run(request, transport, scenarios, token), token);
        this.Changed?.Invoke();
        return new ScenarioRunStarted(runId, scenarios.Count);
    }


    public void Cancel()
    {
        lock (this.sync)
            this.cts?.Cancel();
    }


    async Task Run(ScenarioRunRequest request, Type transport, IReadOnlyList<Scenario> scenarios, CancellationToken cancellationToken)
    {
        var work = Path.Combine(Path.GetTempPath(), "uht-client", Guid.NewGuid().ToString("N"));
        var target = new ScenarioTarget(request.TargetHostId, request.TargetName);
        var patience = request.Patience > 0 ? request.Patience : DeviceTransports.DefaultPatience(request.Transport);
        logger.LogInformation("Running {Count} scenarios against {Target} over {Transport}", scenarios.Count, target, request.Transport);

        try
        {
            await state.EnsureStarted().ConfigureAwait(false);
            if (client.Status != HubClientStatus.Disconnected)
                await client.Disconnect().ConfigureAwait(false);

            // two scenarios in a row that couldn't even reach the host: the rest can't either - fail them now instead of
            // letting each wait out its timeout
            // over Bluetooth a host the scanner names wrongly is asked who it is - once per device for the run
            var hostIds = new ScenarioHostIds(x => x.Endpoint<BleHubEndpoint>()?.Id);
            var unreachable = 0;
            string? why = null;
            foreach (var scenario in scenarios)
            {
                cancellationToken.ThrowIfCancellationRequested();
                this.Update(s => s with { Current = scenario.Name, Step = null, CurrentStarted = DateTimeOffset.UtcNow });

                ScenarioRunResult wire;
                if (unreachable >= 2)
                {
                    wire = new ScenarioRunResult(scenario.Name, false, 0, $"not run - the host was never reached ({why})", null, [], []);
                }
                else
                {
                    var context = new ScenarioContext(client, transport, target, $"uht-{DeviceTestPlatform.Name}", work, server.HostId, patience, sideClient: sideClient, hostIds: hostIds);
                    context.StepChanged += step => this.Update(s => s with { Step = step });
                    var result = await ScenarioRunner.RunOne(context, scenario, cancellationToken).ConfigureAwait(false);
                    logger.LogInformation("{Scenario}: {Outcome} {Message}", result.Name, result.Outcome, result.Message);

                    unreachable = result.Outcome == ScenarioOutcome.Passed || context.ReachedHost ? 0 : unreachable + 1;
                    why = result.Message;
                    wire = new ScenarioRunResult(result.Name, result.Outcome == ScenarioOutcome.Passed, result.DurationMs, result.Message, result.StackTrace, result.Log, result.Metrics);
                }
                this.Update(s => s with { Results = [.. s.Results, wire] });
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Run cancelled");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Run failed");
        }
        finally
        {
            try
            {
                if (client.Status != HubClientStatus.Disconnected)
                    await client.Disconnect().ConfigureAwait(false);
                if (sideClient.Status != HubClientStatus.Disconnected)
                    await sideClient.Disconnect().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Disconnect after the run failed");
            }

            if (Directory.Exists(work))
                Directory.Delete(work, true);

            this.Update(s => s with { Running = false, Current = null, Step = null, CurrentStarted = null });
        }
    }


    void Update(Func<ScenarioRunStatus, ScenarioRunStatus> change)
    {
        lock (this.sync)
            this.status = change(this.status);
        this.Changed?.Invoke();
    }
}
