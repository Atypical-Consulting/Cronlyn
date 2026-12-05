using Cronlyn.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cronlyn.Engine;

/// <summary>Reads what needs attention from storage (<see cref="IJobScheduler.GetHealthAsync"/>). Read-only.</summary>
internal static class HealthReader
{
    private static readonly TimeSpan DeadNodeWindow = TimeSpan.FromHours(24);

    public static async Task<SchedulerHealth> ReadAsync(
        IJobStorage storage, JobRegistry registry, CronlynBuilder options, SecretRedactor redactor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The alert rules' items (Failing, Slow, MissedDeadline, NoRecentSuccess), as the alerts read them: one model for both.
        var items = FromAlertRules(await AlertRules.AllAsync(storage, registry, redactor, now, cancellationToken));
        var nodes = await storage.GetNodesAsync(cancellationToken);
        var live = nodes.Where(n => n.Status == NodeStatus.Active).ToList();

        // ponytail: one count query per registered job and check; fine for tens of job types, a grouped query if apps register hundreds.
        foreach (var job in registry.All.OrderBy(j => j.Name, StringComparer.Ordinal))
        {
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

        string? cursor = null;
        do
        {
            var page = await storage.QueryRecurringJobsAsync(null, cursor, JobScheduler.MaxPage, cancellationToken);
            foreach (var recurring in page.Items.Where(r => r.IsPaused))
            {
                items.Add(new HealthItem(
                    HealthItemKind.Paused,
                    recurring.Name,
                    $"The recurring job '{recurring.Name}' is paused{JobDiagnoser.PausedBy(recurring.PausedBy, recurring.PausedAt, recurring.PauseReason)}.",
                    1,
                    recurring.PausedAt));
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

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

    /// <summary>The alert rules' items as health items, the target being the job: one per execution for <see cref="HealthItemKind.Slow"/>.</summary>
    internal static List<HealthItem> FromAlertRules(IReadOnlyList<AlertItem> alerts)
        => [.. alerts.Select(a => new HealthItem(a.Kind, a.JobName, a.Message, 1, a.Since))];
}
