using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Engine;

/// <summary>The poll job <c>&lt;job&gt;:poll</c> of each job that runs on a poll (<c>job.RunOnPoll</c>), declared as a recurring job of the same name.</summary>
internal static class PollTriggers
{
    /// <summary>The key/value scope of the cursors, keyed by the polling job's name.</summary>
    internal const string CursorScope = "cronlyn-poll";

    /// <summary>The shortest time between two polls.</summary>
    internal static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(1);

    /// <summary>How many items one storage batch holds.</summary>
    private const int BatchSize = 500;

    /// <summary>The name of the poll job, and of its recurring job, of <paramref name="pollingJob"/>.</summary>
    internal static string JobName(string pollingJob) => $"{pollingJob}:poll";

    /// <summary>
    /// Registers a poll job for each job that runs on a poll, in the job's queue, with no retries (the next occurrence is the retry), and
    /// declares its recurring job. Fails the configuration when a poll interval is under 1 second.
    /// </summary>
    internal static void Register(CronlynBuilder builder)
    {
        foreach (var job in builder.Jobs.Where(j => j.Options.Poll is not null).ToList())
        {
            var trigger = job.Options.Poll!;
            if (trigger.Every < MinimumInterval)
            {
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The job '{job.Name}' polls every {trigger.Every}, under the minimum interval of 1 second.",
                    "Pass an interval of at least 1 second to job.RunOnPoll.");
            }

            var name = JobName(job.Name);
            var options = new JobBuilder { Queue = job.Options.Queue, Retry = RetryPolicy.Exponential(1, TimeSpan.Zero) };
            options.AddSchedule(name, new RecurringSchedule { Interval = trigger.Every }, null);
            builder.Add(new JobDefinition(name, typeof(PollJob), null, null, null, null, options,
                invoker: (services, context, _, cancellationToken) => PollAsync(services, context, job, trigger, cancellationToken),
                serializePayload: null));
        }
    }

    /// <summary>
    /// Reads the cursor, runs the poll in the execution's scope, enqueues one job per item with its key as idempotency key, then saves the
    /// cursor the poll set. A failure anywhere fails the execution before the cursor is saved, so the next poll reads the same items again.
    /// </summary>
    private static async Task<string?> PollAsync(IServiceProvider services, JobContext context, JobDefinition job, PollTrigger trigger, CancellationToken cancellationToken)
    {
        var storage = services.GetRequiredService<IJobStorage>();
        var saved = await storage.GetValueAsync(CursorScope, job.Name, cancellationToken);
        var poll = new PollContext(saved, services);
        var items = await trigger.Poll(poll, cancellationToken);
        if (items.Any(i => string.IsNullOrEmpty(i.Key)))
        {
            throw new CronlynException(
                CronlynErrorCodes.InvalidRequest,
                $"An item key is empty in the poll of the job '{job.Name}'; nothing was enqueued.",
                "Return a key for every PollItem, such as the item's id and version.");
        }

        var scheduler = (JobScheduler)services.GetRequiredService<IJobScheduler>();
        var created = 0;
        foreach (var batch in items.Chunk(BatchSize))
        {
            var results = await scheduler.EnqueueBatchAsync(
                [.. batch.Select(i => (job, job.SerializePayload(i.Payload), (EnqueueOptions?)new EnqueueOptions
                {
                    IdempotencyKey = i.Key,
                    ReservedTags = trigger.KeyTag is { } tag ? new Dictionary<string, string>(StringComparer.Ordinal) { [tag] = i.Key } : null,
                }))], cancellationToken);
            created += results.Count(r => r.Created);
        }

        if (poll.Cursor is { } cursor && cursor != saved)
        {
            await storage.SetValueAsync(CursorScope, job.Name, cursor, cancellationToken: cancellationToken);
        }

        context.Summary = $"{items.Count} item{(items.Count == 1 ? "" : "s")}, {created} new job{(created == 1 ? "" : "s")}";
        return null;
    }

    /// <summary>The job type of a poll job: it has no class of its own.</summary>
    internal sealed class PollJob;
}
