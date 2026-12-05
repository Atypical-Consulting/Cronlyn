using System.Globalization;
using Cronlyn.Storage;

namespace Cronlyn.Engine;

/// <summary>Something wrong with a job, found from what the storage holds.</summary>
/// <param name="Kind">What is wrong.</param>
/// <param name="JobName">The job.</param>
/// <param name="IncidentId">The same for every node that finds the same problem; pairs the opened and recovered messages.</param>
/// <param name="Since">When the problem started.</param>
/// <param name="Message">A sentence for humans, secrets redacted.</param>
/// <param name="JobId">The execution concerned (the slow one, the first dead-lettered one); null for the deadline rules.</param>
/// <remarks>Its kind is one of the four <see cref="Cronlyn.HealthItemKind"/> values the alert rules find: Failing, Slow, MissedDeadline, NoRecentSuccess.</remarks>
internal sealed record AlertItem(HealthItemKind Kind, string JobName, string IncidentId, DateTimeOffset Since, string Message, JobId? JobId = null)
{
    /// <summary>The storage key of the item's open state, read before a message is sent: one incident at a time per key.</summary>
    public string StateKey => Kind switch
    {
        HealthItemKind.Failing => $"{JobName}:failing",
        HealthItemKind.MissedDeadline => $"{JobName}:deadline",
        HealthItemKind.NoRecentSuccess => $"{JobName}:window",
        _ => IncidentId,
    };
}

/// <summary>A job's <c>RequireSuccessBy</c> rule.</summary>
/// <param name="Cron">The deadlines.</param>
/// <param name="TimeZone">The IANA time zone of the deadlines; null for UTC.</param>
/// <param name="Grace">How long after a deadline the job is still on time.</param>
internal sealed record SuccessDeadline(string Cron, string? TimeZone, TimeSpan Grace)
{
    private static readonly TimeSpan[] Lookbacks = [TimeSpan.FromHours(1), TimeSpan.FromDays(1), TimeSpan.FromDays(8), TimeSpan.FromDays(32), TimeSpan.FromDays(367), TimeSpan.FromDays(4 * 366)];

    /// <summary>The latest deadline whose grace has passed at <paramref name="now"/>, and the deadline before it; null when there is none.</summary>
    public (DateTimeOffset Deadline, DateTimeOffset? Previous)? LatestDue(DateTimeOffset now)
    {
        var schedule = CronSchedule.Parse(Cron, TimeZone);
        return Previous(schedule, now - Grace + TimeSpan.FromTicks(1)) is { } deadline ? (deadline, Previous(schedule, deadline)) : null;
    }

    /// <summary>When the next deadline still ahead at <paramref name="now"/> stops being on time: the deadline plus its grace.</summary>
    public DateTimeOffset? NextDue(DateTimeOffset now) => CronSchedule.Parse(Cron, TimeZone).Next(now - Grace) is { } next ? next + Grace : null;

    public string Describe(DateTimeOffset deadline)
    {
        var zone = CronSchedule.FindZone(TimeZone);
        var local = TimeZoneInfo.ConvertTime(deadline, zone);
        return string.Create(CultureInfo.InvariantCulture, $"{local:yyyy-MM-dd HH:mm} ({TimeZone ?? "UTC"})");
    }

    // The last occurrence strictly before the instant: widening windows, so a minutely cron reads an hour and a yearly one a few years.
    private static DateTimeOffset? Previous(CronSchedule schedule, DateTimeOffset before)
    {
        foreach (var lookback in Lookbacks)
        {
            if (schedule.Between(before - lookback, before - TimeSpan.FromTicks(1), int.MaxValue) is [.., var last])
            {
                return last;
            }
        }

        return null;
    }
}

/// <summary>Finds the health items of a job from what the storage holds.</summary>
internal static class AlertRules
{
    internal const string Scope = "alerts";
    private const int StreakScan = 100;
    private static readonly JobState[] Finished = [JobState.Succeeded, JobState.DeadLettered];

    internal static string RegisteredKey(string jobName) => $"{jobName}:registered";

    /// <summary>The <see cref="HealthItemKind.Failing"/> item: the last <c>FailingAfter</c> finished executions are all dead-lettered.</summary>
    internal static async Task<AlertItem?> FailingAsync(IJobStorage storage, JobDefinition job, SecretRedactor redactor, CancellationToken cancellationToken)
    {
        var limit = Math.Max(job.Options.FailingAfter, StreakScan);
        var page = await storage.QueryJobsAsync(new JobQuery { JobName = job.Name, States = Finished, Limit = limit }, cancellationToken);
        var streak = page.Items.TakeWhile(j => j.State == JobState.DeadLettered).ToList();
        if (streak.Count < job.Options.FailingAfter || streak.Count == 0)
        {
            return null;
        }

        // The incident is named after the first dead-lettered execution of the streak, so every node that sees the streak names it the same.
        var first = streak[^1];
        var latest = streak[0];
        var attempts = await storage.GetAttemptsAsync(latest.Id, cancellationToken);
        var failed = attempts.LastOrDefault(a => a.Outcome is AttemptOutcome.Failed or AttemptOutcome.TimedOut);
        var error = failed switch
        {
            null => latest.ErrorCode ?? "no error recorded",
            { Outcome: AttemptOutcome.TimedOut } => "timed out",
            _ => $"{failed.ExceptionType}: {redactor.Redact(failed.ExceptionMessage ?? "")}",
        };
        var message = job.Options.FailingAfter == 1
            ? $"{job.Name} is failing: its last execution was dead-lettered ({error})."
            : $"{job.Name} is failing: it failed {streak.Count} times in a row (last error: {error}).";
        return new AlertItem(HealthItemKind.Failing, job.Name, $"{job.Name}:failing:{first.Id}", first.FinishedAt ?? first.CreatedAt, message, first.Id);
    }

    /// <summary>The <see cref="HealthItemKind.NoRecentSuccess"/> item of a job with <c>RequireSuccessWithin</c>.</summary>
    internal static async Task<AlertItem?> NoRecentSuccessAsync(IJobStorage storage, JobDefinition job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (job.Options.SuccessWindow is not { } window)
        {
            return null;
        }

        var (lastSuccess, since) = await WindowStartAsync(storage, job.Name, cancellationToken);
        if (since is not { } start || now - start <= window)
        {
            return null;
        }

        var id = $"{job.Name}:window:{(lastSuccess is { } at ? at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : "never")}";
        return new AlertItem(HealthItemKind.NoRecentSuccess, job.Name, id, start + window, $"{job.Name} has not succeeded for {Humanize(window)}.");
    }

    /// <summary>The <see cref="HealthItemKind.MissedDeadline"/> item of a job with <c>RequireSuccessBy</c>.</summary>
    internal static async Task<AlertItem?> MissedDeadlineAsync(IJobStorage storage, JobDefinition job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (job.Options.Deadline is not { } deadline || deadline.LatestDue(now) is not { } due)
        {
            return null;
        }

        // Only the deadlines after the job was first registered are judged: a deploy just after a deadline is not late.
        var registered = await storage.GetValueAsync(Scope, RegisteredKey(job.Name), cancellationToken);
        if (registered is null
            || !DateTimeOffset.TryParse(registered, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var registeredAt)
            || due.Deadline <= registeredAt)
        {
            return null;
        }

        if (await LastSuccessAsync(storage, job.Name, cancellationToken) is { } success && (due.Previous is not { } previous || success > previous))
        {
            return null;
        }

        var id = $"{job.Name}:deadline:{due.Deadline.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}";
        return new AlertItem(HealthItemKind.MissedDeadline, job.Name, id, due.Deadline + deadline.Grace, $"{job.Name} missed its deadline of {deadline.Describe(due.Deadline)}.");
    }

    /// <summary>The <see cref="HealthItemKind.Slow"/> items of a job with <c>SlowAfter</c>: one per execution running longer.</summary>
    internal static async Task<IReadOnlyList<AlertItem>> SlowAsync(IJobStorage storage, JobDefinition job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (job.Options.SlowAfter is not { } limit)
        {
            return [];
        }

        var running = await storage.QueryJobsAsync(new JobQuery { JobName = job.Name, States = [JobState.Running], Limit = 500 }, cancellationToken);
        return [.. running.Items.Where(j => j.StartedAt is { } started && now - started >= limit).Select(j => Slow(job.Name, j.Id, j.StartedAt!.Value, limit))];
    }

    internal static AlertItem Slow(string jobName, JobId jobId, DateTimeOffset startedAt, TimeSpan limit)
        => new(HealthItemKind.Slow, jobName, $"{jobName}:slow:{jobId}", startedAt + limit, $"The execution {jobId} of {jobName} has been running for longer than its limit of {Humanize(limit)}.", jobId);

    /// <summary>Every health item of the registered jobs, for the dashboard and the health checks.</summary>
    internal static async Task<IReadOnlyList<AlertItem>> AllAsync(IJobStorage storage, JobRegistry registry, SecretRedactor redactor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var items = new List<AlertItem>();
        foreach (var job in registry.All.OrderBy(j => j.Name, StringComparer.Ordinal))
        {
            if (await FailingAsync(storage, job, redactor, cancellationToken) is { } failing)
            {
                items.Add(failing);
            }

            items.AddRange(await SlowAsync(storage, job, now, cancellationToken));
            if (await MissedDeadlineAsync(storage, job, now, cancellationToken) is { } missed)
            {
                items.Add(missed);
            }

            if (await NoRecentSuccessAsync(storage, job, now, cancellationToken) is { } stale)
            {
                items.Add(stale);
            }
        }

        return items;
    }

    /// <summary>
    /// The last success, and when the success window started: that success, or else when the job's first recurring job was created or its
    /// first execution enqueued. No window (<c>Since</c> null) once every recurring job of the job has ended: no success is expected any more.
    /// </summary>
    internal static async Task<(DateTimeOffset? LastSuccess, DateTimeOffset? Since)> WindowStartAsync(IJobStorage storage, string jobName, CancellationToken cancellationToken)
    {
        var lastSuccess = await LastSuccessAsync(storage, jobName, cancellationToken);
        var recurring = await RecurringJobsOfAsync(storage, jobName, cancellationToken);
        if (recurring.Count > 0 && recurring.All(r => r.NextDueAt is null))
        {
            return (lastSuccess, null);
        }

        var since = lastSuccess
            ?? recurring.Min(r => (DateTimeOffset?)r.CreatedAt)
            ?? ((await storage.QueryJobsAsync(new JobQuery { JobName = jobName, OldestFirst = true, Limit = 1 }, cancellationToken)).Items is [var first, ..] ? first.CreatedAt : null);
        return (lastSuccess, since);
    }

    internal static async Task<DateTimeOffset?> LastSuccessAsync(IJobStorage storage, string jobName, CancellationToken cancellationToken)
        => (await storage.QueryJobsAsync(new JobQuery { JobName = jobName, States = [JobState.Succeeded], Limit = 1 }, cancellationToken)).Items is [var last, ..] ? last.FinishedAt : null;

    internal static string Humanize(TimeSpan span) => span switch
    {
        { TotalSeconds: < 60 } => Plural((int)span.TotalSeconds, "second"),
        { Seconds: 0, TotalMinutes: < 60 } => Plural((int)span.TotalMinutes, "minute"),
        { Seconds: 0, Minutes: 0 } => Plural((int)span.TotalHours, "hour"),
        { Seconds: 0 } => $"{Plural((int)span.TotalHours, "hour")} {Plural(span.Minutes, "minute")}",
        _ => Plural((int)span.TotalSeconds, "second"),
    };

    private static string Plural(int count, string unit) => string.Create(CultureInfo.InvariantCulture, $"{count} {unit}{(count == 1 ? "" : "s")}");

    /// <summary>Every recurring job of a job type, all pages.</summary>
    internal static async Task<List<RecurringJob>> RecurringJobsOfAsync(IJobStorage storage, string jobName, CancellationToken cancellationToken)
    {
        var all = new List<RecurringJob>();
        string? cursor = null;
        do
        {
            var page = await storage.QueryRecurringJobsAsync(jobName, cursor, JobScheduler.MaxPage, cancellationToken);
            all.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return all;
    }
}
