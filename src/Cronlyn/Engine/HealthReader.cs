using System.Globalization;
using Cronlyn.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cronlyn.Engine;

/// <summary>Reads what needs attention from storage (<see cref="IJobScheduler.GetHealthAsync"/>). Read-only.</summary>
internal static class HealthReader
{
    private static readonly TimeSpan DeadNodeWindow = TimeSpan.FromHours(24);

    public static async Task<SchedulerHealth> ReadAsync(
        IJobStorage storage, JobRegistry registry, CronlynBuilder options, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var items = new List<HealthItem>();
        var nodes = await storage.GetNodesAsync(cancellationToken);
        var live = nodes.Where(n => n.Status == NodeStatus.Active).ToList();

        // ponytail: one count query per registered job and check; fine for tens of job types, a grouped query if apps register hundreds.
        foreach (var job in registry.All.OrderBy(j => j.Name, StringComparer.Ordinal))
        {
            if (job.Options.SuccessWindow is { } window && await NoRecentSuccessAsync(storage, job.Name, window, now, cancellationToken) is { } stale)
            {
                items.Add(stale);
            }

            var queue = job.Options.Queue ?? "default";
            if (JobDiagnoser.NoLiveNode(live, job.Name, job.Options.RequiredRoles, queue) is { } why)
            {
                var waiting = (int)await storage.CountJobsAsync(new JobQuery { JobName = job.Name, States = [JobState.Enqueued] }, cancellationToken);
                if (waiting > 0)
                {
                    items.Add(new HealthItem(HealthItemKind.NoLiveNode, job.Name, $"{waiting} '{job.Name}' jobs wait: {why}", waiting, null));
                }
            }

            var dead = (int)await storage.CountJobsAsync(new JobQuery { JobName = job.Name, States = [JobState.DeadLettered] }, cancellationToken);
            if (dead > 0)
            {
                var latest = (await storage.QueryJobsAsync(new JobQuery { JobName = job.Name, States = [JobState.DeadLettered], Limit = 1 }, cancellationToken)).Items;
                var at = latest is [var last, ..] ? last.FinishedAt ?? last.CreatedAt : (DateTimeOffset?)null;
                items.Add(new HealthItem(
                    HealthItemKind.DeadLettered, job.Name, $"'{job.Name}' has {dead} dead-lettered {(dead == 1 ? "job" : "jobs")}.", dead, at));
            }
        }

        foreach (var recurring in await storage.GetRecurringJobsAsync(cancellationToken))
        {
            if (recurring.IsPaused)
            {
                items.Add(new HealthItem(
                    HealthItemKind.Paused,
                    recurring.Name,
                    $"The recurring job '{recurring.Name}' is paused{JobDiagnoser.PausedBy(recurring.PausedBy, recurring.PausedAt, recurring.PauseReason)}.",
                    1,
                    recurring.PausedAt));
            }
        }

        foreach (var queue in QueuePauses.Known(options, registry))
        {
            if (await QueuePauses.GetAsync(storage, queue, cancellationToken) is { IsPaused: true } pause)
            {
                items.Add(new HealthItem(
                    HealthItemKind.QueuePaused,
                    queue,
                    $"The queue '{queue}' is paused{JobDiagnoser.PausedBy(pause.PausedBy, pause.PausedAt, pause.PauseReason)}.",
                    1,
                    pause.PausedAt));
            }
        }

        foreach (var node in nodes.Where(n => n.Status == NodeStatus.Dead && now - n.LastHeartbeatAt <= DeadNodeWindow))
        {
            items.Add(new HealthItem(
                HealthItemKind.NodeDead, node.NodeId, $"The node '{node.NodeId}' was marked dead; its last heartbeat was at {node.LastHeartbeatAt:O}.", 1, node.LastHeartbeatAt));
        }

        var sorted = items.OrderBy(i => i.Kind).ToList(); // stable: within a kind, in the order found
        var status = sorted.Count == 0 ? HealthStatus.Healthy : sorted[0].Kind <= HealthItemKind.NoLiveNode ? HealthStatus.Unhealthy : HealthStatus.Degraded;
        return new SchedulerHealth(status, sorted);
    }

    /// <summary>A <see cref="HealthItemKind.NoRecentSuccess"/> item when the job has not succeeded within its window, as the job's health check reads it.</summary>
    private static async Task<HealthItem?> NoRecentSuccessAsync(IJobStorage storage, string jobName, TimeSpan window, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var succeeded = (await storage.QueryJobsAsync(new JobQuery { JobName = jobName, States = [JobState.Succeeded], Limit = 1 }, cancellationToken)).Items;
        var lastSuccess = succeeded.Count > 0 ? succeeded[0] : null;
        var since = lastSuccess?.FinishedAt
            ?? (await storage.GetRecurringJobAsync(jobName, cancellationToken))?.CreatedAt
            ?? ((await storage.QueryJobsAsync(new JobQuery { JobName = jobName, OldestFirst = true, Limit = 1 }, cancellationToken)).Items is [var first, ..] ? first.CreatedAt : null);
        if (since is not { } start || now - start <= window)
        {
            return null;
        }

        return new HealthItem(
            HealthItemKind.NoRecentSuccess,
            jobName,
            lastSuccess is null
                ? $"'{jobName}' has not succeeded since {start:O}, longer than its success window of {Describe(window)}."
                : $"'{jobName}' last succeeded at {start:O}, longer ago than its success window of {Describe(window)}.",
            1,
            lastSuccess?.FinishedAt);
    }

    /// <summary>A duration in words: "1 day", "6 hours", "90 minutes".</summary>
    internal static string Describe(TimeSpan span)
    {
        static string Plural(double value, string unit) => $"{value.ToString(CultureInfo.InvariantCulture)} {unit}{(value == 1 ? "" : "s")}";
        return span.TotalDays >= 1 && span.TotalDays == Math.Floor(span.TotalDays) ? Plural(span.TotalDays, "day")
            : span.TotalHours >= 1 && span.TotalHours == Math.Floor(span.TotalHours) ? Plural(span.TotalHours, "hour")
            : span.TotalMinutes >= 1 && span.TotalMinutes == Math.Floor(span.TotalMinutes) ? Plural(span.TotalMinutes, "minute")
            : Plural(span.TotalSeconds, "second");
    }
}
