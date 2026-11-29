using System.Diagnostics;

namespace Shiny.UniversalHubs.Scenarios;

public enum ScenarioOutcome
{
    Passed,
    Failed
}


public sealed record ScenarioResult(
    string Name,
    ScenarioOutcome Outcome,
    double DurationMs,
    string? Message,
    string? StackTrace,
    string[] Log,
    Dictionary<string, double> Metrics
);


/// <summary>
/// Runs scenarios one after another against one host over one transport. A failure doesn't stop the run - the next
/// scenario reconnects if it has to.
/// </summary>
public static class ScenarioRunner
{
    public static async Task<IReadOnlyList<ScenarioResult>> Run(
        Func<ScenarioContext> createContext,
        IEnumerable<Scenario> scenarios,
        Action<ScenarioResult>? onResult = null,
        CancellationToken cancellationToken = default
    )
    {
        var results = new List<ScenarioResult>();
        foreach (var scenario in scenarios)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await RunOne(createContext(), scenario, cancellationToken).ConfigureAwait(false);
            results.Add(result);
            onResult?.Invoke(result);
        }
        return results;
    }


    public static async Task<ScenarioResult> RunOne(ScenarioContext context, Scenario scenario, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(context.Timeout(scenario.Timeout));
        context.CancellationToken = cts.Token;

        var timer = Stopwatch.StartNew();
        try
        {
            await scenario.Run(context).WaitAsync(cts.Token).ConfigureAwait(false);
            return Result(context, scenario, ScenarioOutcome.Passed, timer, null);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Result(context, scenario, ScenarioOutcome.Failed, timer, new TimeoutException($"{scenario.Name} did not finish within {context.Timeout(scenario.Timeout)}"));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Result(context, scenario, ScenarioOutcome.Failed, timer, ex);
        }
    }


    static ScenarioResult Result(ScenarioContext context, Scenario scenario, ScenarioOutcome outcome, Stopwatch timer, Exception? error) => new(
        scenario.Name,
        outcome,
        timer.Elapsed.TotalMilliseconds,
        error?.Message,
        error is ScenarioException ? null : error?.ToString(),
        context.Log.ToArray(),
        context.Metrics.ToDictionary()
    );
}
