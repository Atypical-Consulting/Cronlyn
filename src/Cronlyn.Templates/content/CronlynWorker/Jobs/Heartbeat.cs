using Cronlyn;

namespace CronlynWorker.Jobs;

/// <summary>A sample recurring job. The source generator turns it into <c>cronlyn.AddHeartbeatJob()</c>.</summary>
[CronlynJob("heartbeat")]
public sealed class Heartbeat(ILogger<Heartbeat> logger) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Heartbeat, attempt {Attempt}", context.Attempt);
        return Task.CompletedTask;
    }
}
