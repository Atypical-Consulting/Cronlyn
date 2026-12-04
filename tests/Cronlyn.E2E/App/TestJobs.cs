using Cronlyn;

namespace E2ESetup;

/// <summary>Runs about 8 seconds, logging a line and reporting progress every second.</summary>
[CronlynJob("slow-progress")]
public sealed class SlowProgress(ILogger<SlowProgress> logger, TimeProvider time) : IJob
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        for (var step = 1; step <= 8; step++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), time, cancellationToken);
            logger.LogInformation("Step {Step} of 8", step);
            await context.ReportProgressAsync(step * 100 / 8);
        }
    }
}

/// <summary>Always fails, after logging a (fake) connection string with a password.</summary>
[CronlynJob("always-fails")]
public sealed class AlwaysFails(ILogger<AlwaysFails> logger) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogWarning("Connecting with Server=invoices;User Id=app;Password=hunter2");
        throw new TimeoutException("The invoice service did not answer within 30 seconds.");
    }
}
