using Cronlyn.Storage;

namespace Cronlyn.Engine;

/// <summary>
/// Answers "why didn't this job run?" from what storage holds: the recurring job, its last occurrence, the queue, the live nodes, the limits,
/// and the execution's state and last attempt. Read-only.
/// </summary>
internal static class JobDiagnoser
{
    private static readonly JobState[] Waiting = [JobState.Scheduled, JobState.Enqueued];

    public static async Task<JobDiagnosis> DiagnoseAsync(
        IJobStorage storage, JobRegistry registry, DateTimeOffset now, string jobName, JobExecution? execution, CancellationToken cancellationToken)
    {
        var findings = new List<DiagnosisFinding>();
        void Add(DiagnosisCheck check, string message)
        {
            // A postponed execution's finding already says when it is due: NotDueYet would repeat it.
            if (findings.All(f => f.Check != check) && !(check == DiagnosisCheck.NotDueYet && findings.Any(f => f.Check == DiagnosisCheck.Postponed)))
            {
                findings.Add(new DiagnosisFinding(check, message));
            }
        }

        var definition = registry.Find(jobName);
        // ponytail: the job type's first 50 recurring jobs; a job type with more is diagnosed on those.
        var recurringJobs = (await storage.QueryRecurringJobsAsync(jobName, null, 50, cancellationToken)).Items;
        execution ??= await SubjectAsync(storage, jobName, cancellationToken);
        var waiting = execution is null || Waiting.Contains(execution.State);

        foreach (var recurring in recurringJobs)
        {
            if (recurring.IsPaused)
            {
                Add(DiagnosisCheck.Paused, $"The recurring job '{recurring.Name}' is paused{PausedBy(recurring.PausedBy, recurring.PausedAt, recurring.PauseReason)}: its occurrences create no execution until it is resumed.");
            }
            else if (recurring.NextDueAt is null && recurring.OccurrenceCount >= recurring.Schedule.MaxOccurrences)
            {
                Add(DiagnosisCheck.Ended, $"The recurring job '{recurring.Name}' has ended: it reached its {recurring.Schedule.MaxOccurrences} occurrences.");
            }
            else if (recurring.NextDueAt is null && recurring.Schedule.EndAt is { } end)
            {
                Add(DiagnosisCheck.Ended, $"The recurring job '{recurring.Name}' has ended: its end date {end:O} has passed.");
            }
        }

        var queue = execution?.Queue ?? definition?.Options.Queue ?? "default";
        if (waiting && await QueuePauses.GetAsync(storage, queue, cancellationToken) is { IsPaused: true } pause)
        {
            Add(DiagnosisCheck.QueuePaused, $"The queue '{queue}' is paused{PausedBy(pause.PausedBy, pause.PausedAt, pause.PauseReason)}: none of its jobs starts until it is resumed.");
        }

        foreach (var recurring in recurringJobs)
        {
            if (recurring.LastOccurrence is { } last)
            {
                await CheckLastOccurrenceAsync(storage, recurring.Name, last, definition, Add, cancellationToken);
            }
        }

        await CheckNodesAsync(storage, jobName, definition, queue, Add, cancellationToken);

        if (execution is { } job)
        {
            if (waiting && job.Metadata.TryGetValue(Calendars.PostponedFromKey, out var from) && job.Metadata.TryGetValue(Calendars.PostponeReasonKey, out var why))
            {
                Add(DiagnosisCheck.Postponed, $"The execution is postponed from {from} to {job.DueAt.ToUniversalTime():O}: {why}.");
            }

            await CheckExecutionAsync(storage, job, definition, now, waiting, Add, cancellationToken);
        }
        else if (recurringJobs.Where(r => !r.IsPaused && r.NextDueAt is not null).Min(r => r.NextDueAt) is { } next)
        {
            Add(DiagnosisCheck.NotDueYet, $"No execution of '{jobName}' is waiting; its next occurrence is at {next:O}.");
        }

        return new JobDiagnosis(jobName, execution?.Id, [.. findings.OrderBy(f => f.Check)]);
    }

    /// <summary>" by alice at ... (reason)" for a pause, from what is known of it.</summary>
    internal static string PausedBy(string? by, DateTimeOffset? at, string? reason)
        => (by is null ? "" : $" by {by}") + (at is { } since ? FormattableString.Invariant($" since {since.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}") : "") + (string.IsNullOrEmpty(reason) ? "" : $" ({reason})");

    /// <summary>The execution a name-only diagnosis is about: the latest waiting one, else the latest one.</summary>
    private static async Task<JobExecution?> SubjectAsync(IJobStorage storage, string jobName, CancellationToken cancellationToken)
        => (await storage.QueryJobsAsync(new JobQuery { JobName = jobName, States = Waiting, Limit = 1 }, cancellationToken)).Items is [var waiting, ..]
            ? waiting
            : (await storage.QueryJobsAsync(new JobQuery { JobName = jobName, Limit = 1 }, cancellationToken)).Items is [var latest, ..] ? latest : null;

    private static async Task CheckLastOccurrenceAsync(
        IJobStorage storage, string jobName, DateTimeOffset last, JobDefinition? definition, Action<DiagnosisCheck, string> add, CancellationToken cancellationToken)
    {
        // ponytail: looks for the occurrence among the recurring job's 50 latest executions; enough for a diagnosis, not an audit.
        var key = ScheduleMath.OccurrenceKey(jobName, last);
        var recent = await storage.QueryJobsAsync(new JobQuery { RecurringJobName = jobName, Limit = 50 }, cancellationToken);
        if (recent.Items.FirstOrDefault(j => j.OccurrenceKey == key) is not { } occurrence)
        {
            add(DiagnosisCheck.Misfired, $"The occurrence of {last:O} has no execution: it was missed while no node was up, and the misfire policy "
                + $"{definition?.Options.Misfire.ToString() ?? "of the job"} did not catch it up.");
        }
        else if (occurrence.State == JobState.Skipped)
        {
            if (occurrence.Metadata.TryGetValue(Calendars.SkipReasonKey, out var reason))
            {
                add(DiagnosisCheck.CalendarSkipped, $"The occurrence of {last:O} was skipped: {reason}.");
            }
            else
            {
                add(DiagnosisCheck.OverlapSkipped, $"The occurrence of {last:O} was skipped: the previous run was still running (overlap policy Skip).");
            }
        }
    }

    private static async Task CheckNodesAsync(
        IJobStorage storage, string jobName, JobDefinition? definition, string queue, Action<DiagnosisCheck, string> add, CancellationToken cancellationToken)
    {
        var live = (await storage.GetNodesAsync(cancellationToken)).Where(n => n.Status == NodeStatus.Active).ToList();
        if (NoLiveNode(live, jobName, definition?.Options.RequiredRoles ?? [], queue) is { } message)
        {
            add(DiagnosisCheck.NoLiveNode, message);
        }
    }

    /// <summary>Why no live node can run a job of <paramref name="jobName"/> on <paramref name="queue"/>, or null when one can.</summary>
    internal static string? NoLiveNode(IReadOnlyList<NodeInfo> live, string jobName, IReadOnlyList<string> roles, string queue)
    {
        if (live.Count == 0)
        {
            return "No node is alive: no job runs until a worker starts.";
        }

        var withRoles = live.Where(n => roles.All(n.Roles.Contains)).ToList();
        if (withRoles.Count == 0)
        {
            return $"'{jobName}' requires the role {string.Join(", ", roles)}, which no live node has.";
        }

        return withRoles.Any(n => n.Queues is null || n.Queues.Contains(queue, StringComparer.Ordinal))
            ? null
            : $"'{jobName}' runs on the queue {queue}, which no live node claims.";
    }

    private static async Task CheckExecutionAsync(
        IJobStorage storage, JobExecution job, JobDefinition? definition, DateTimeOffset now, bool waiting, Action<DiagnosisCheck, string> add, CancellationToken cancellationToken)
    {
        if (job.State == JobState.Expired)
        {
            add(DiagnosisCheck.Expired, $"Execution {job.Id} expired at {job.FinishedAt ?? job.ExpiresAt:O}: it waited longer than its time-to-live without starting.");
        }

        if (job.ErrorCode == CronlynErrorCodes.LlmBudgetExceeded)
        {
            add(DiagnosisCheck.LlmBudget, $"Execution {job.Id} used its whole LLM token budget and was dead-lettered ({CronlynErrorCodes.LlmBudgetExceeded}).");
        }

        if (await storage.GetAttemptsAsync(job.Id, cancellationToken) is [.., { Outcome: AttemptOutcome.Throttled } attempt]
            && attempt.Metadata.TryGetValue(RateLimiter.ThrottledKey, out var reason) && waiting)
        {
            var until = job.State == JobState.Scheduled ? $" until {job.DueAt:O}" : "";
            switch (reason)
            {
                case RateLimiter.RateLimitReason:
                    add(DiagnosisCheck.RateLimit, $"Attempt {attempt.Number} reached the job's rate limit; the job waits{until}.");
                    break;
                case RateLimiter.CostLimitReason:
                    add(DiagnosisCheck.CostLimit, $"Attempt {attempt.Number} found the queue '{job.Queue}' at its daily LLM cost limit; the job waits{until}.");
                    break;
                case RateLimiter.TokensPerMinuteReason or RateLimiter.ProviderRateLimitReason or RateLimiter.BatchReason:
                    add(DiagnosisCheck.LlmRateLimit, $"Attempt {attempt.Number} was held back by an LLM limit ({reason}); the job waits{until}.");
                    break;
            }
        }

        if (!waiting || definition is null)
        {
            if (job.State == JobState.Scheduled && job.DueAt > now)
            {
                add(DiagnosisCheck.NotDueYet, $"Execution {job.Id} is due at {job.DueAt:O}.");
            }

            return;
        }

        if (definition.Options.MaxConcurrency is { } max
            && await storage.CountJobsAsync(new JobQuery { JobName = job.JobName, States = [JobState.Running] }, cancellationToken) >= max)
        {
            add(DiagnosisCheck.ConcurrencyLimit, $"'{job.JobName}' already runs {max} executions, its MaxConcurrency.");
        }

        if (definition.Options.ExecutionRateLimit is { } limit)
        {
            var (counter, start, key) = RateLimiter.OfJob(definition, limit, job.Payload, now);
            if (await RateLimiter.AddAsync(storage, counter, 0, start, limit.Per, cancellationToken) >= limit.Executions)
            {
                add(DiagnosisCheck.RateLimit, $"'{job.JobName}' started {limit.Executions} executions in the current window (key '{key}'), its rate limit; "
                    + $"the next window starts at {start + limit.Per:O}.");
            }
        }

        if (job.State == JobState.Scheduled && job.DueAt > now)
        {
            add(DiagnosisCheck.NotDueYet, $"Execution {job.Id} is due at {job.DueAt:O}.");
        }
    }
}
