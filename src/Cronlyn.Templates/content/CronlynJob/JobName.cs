using Cronlyn;
using Microsoft.Extensions.Logging;

namespace CronlynApp;

/// <summary>The input of <see cref="JobName"/>. Keep it small: store an id, not the whole entity.</summary>
public sealed record JobNamePayload(string Id);

/// <summary>
/// The source generator turns this class into <c>cronlyn.AddJobNameJob()</c>: call it in <c>AddCronlyn</c>, then enqueue with
/// <c>jobs.EnqueueAsync&lt;JobName&gt;(new JobNamePayload("42"))</c> or schedule it with <c>job.RunOn("0 * * * *")</c>.
/// </summary>
[CronlynJob("job-name")]
public sealed class JobName(ILogger<JobName> logger) : IJob<JobNamePayload>
{
    public Task ExecuteAsync(JobNamePayload payload, JobContext context, CancellationToken cancellationToken)
    {
        // Do the work here. Pass cancellationToken to every async call, so a cancelled or timed-out job stops promptly.
        cancellationToken.ThrowIfCancellationRequested();
        logger.LogInformation("Running job-name for {Id}, attempt {Attempt}", payload.Id, context.Attempt);
        return Task.CompletedTask;
    }
}
