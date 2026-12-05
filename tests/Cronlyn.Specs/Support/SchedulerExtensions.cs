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
}
