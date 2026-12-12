namespace Vereinsmeier.Api.Governance;

/// <summary>
/// Worker role: evaluates circular resolutions soon after their deadline, so that reading the list changes nothing.
/// If a vote or another process evaluates the same circular first, the row version stops this run; the next one finds nothing left.
/// </summary>
public sealed class CircularClosingWorker(IServiceScopeFactory scopes, ILogger<CircularClosingWorker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // First run after one interval, so a fresh database is migrated by then.
            await Task.Delay(Interval, stoppingToken);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var closed = await scope.ServiceProvider.GetRequiredService<GovernanceService>()
                    .CloseExpiredCircularsAsync(scope.ServiceProvider.GetRequiredService<ResolutionService>(), stoppingToken);
                if (closed > 0) log.LogInformation("Circular resolutions: {Count} evaluated after the deadline", closed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Evaluating circular resolutions failed");
            }
        }
    }
}
