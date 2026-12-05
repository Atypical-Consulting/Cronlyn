using Cronlyn.Engine;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Support;

/// <summary>Reads for assertions, built on <see cref="IJobScheduler.QueryJobsAsync"/>.</summary>
public static class SchedulerExtensions
{
    /// <summary>Every execution of a job name, oldest first, following the cursors of <see cref="IJobScheduler.QueryJobsAsync"/>.</summary>
    public static async Task<IReadOnlyList<JobExecution>> GetExecutionsAsync(this IJobScheduler scheduler, string jobName)
    {
        var all = new List<JobExecution>();
        string? cursor = null;
        do
        {
            var page = await scheduler.QueryJobsAsync(new JobFilter { JobName = jobName }, cursor, limit: 500);
            all.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        all.Reverse();
        return all;
    }

    /// <summary>Stores a recurring job directly, as a node declaring it in code would (source Code), due at its next occurrence after <paramref name="now"/>.</summary>
    internal static Task StoreRecurringJobAsync(this IJobStorage storage, string name, string cron, DateTimeOffset now)
        => storage.StoreRecurringJobAsync(name, name, new RecurringSchedule { Cron = cron }, RecurringJobSource.Code, now);

    /// <summary>Stores a recurring job directly (no validation, no calendar check), due at its next occurrence after <paramref name="now"/>.</summary>
    internal static async Task StoreRecurringJobAsync(
        this IJobStorage storage, string name, string jobName, RecurringSchedule schedule, RecurringJobSource source, DateTimeOffset now, string? seedFingerprint = null)
    {
        var job = new RecurringJob
        {
            Name = name,
            JobName = jobName,
            Schedule = schedule,
            Source = source,
            CreatedAt = now,
            UpdatedAt = now,
            SeedFingerprint = seedFingerprint,
            NextDueAt = ScheduleMath.Next(name, schedule, now),
        };
        (await storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = job, ExpectedRevision = 0 })).ShouldBeTrue($"'{name}' is already stored.");
    }

    /// <summary>Every recurring job, following the cursors of <see cref="IJobStorage.QueryRecurringJobsAsync"/>.</summary>
    internal static async Task<IReadOnlyList<RecurringJob>> GetAllRecurringJobsAsync(this IJobStorage storage)
    {
        var all = new List<RecurringJob>();
        string? cursor = null;
        do
        {
            var page = await storage.QueryRecurringJobsAsync(null, cursor, 500);
            all.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return all;
    }
}
