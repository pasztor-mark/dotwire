namespace Dotwire.Readiness;

public sealed class ReadinessService(
    ReadinessState state,
    IReadOnlyList<ReadinessCheck> checks,
    ILogger<ReadinessService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private bool? _lastReady;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await RunRoundAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError("Readiness round failed: {ErrorType}", e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunRoundAsync(CancellationToken ct)
    {
        var results = await Task.WhenAll(checks.Select(async c => new ReadinessResult(c.Name, await c.RunAsync(ct))));
        state.Record(results);

        var ready = state.IsReady;
        if (ready == _lastReady)
        {
            return;
        }

        _lastReady = ready;

        if (ready)
        {
            logger.LogInformation("Readiness: ready");
            return;
        }

        var failures = string.Join(", ", results.Where(x => x.ErrorType is not null)
            .Select(x => $"{x.Check}: {x.ErrorType}"));
        logger.LogWarning("Readiness: not ready ({Failures})", failures.Length > 0 ? failures : "draining");
    }
}