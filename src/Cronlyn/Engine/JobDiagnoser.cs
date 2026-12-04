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
            if (findings.All(f => f.Check != check))
            {
                findings.Add(new DiagnosisFinding(check, message));
            }
        }

        var definition = registry.Find(jobName);
        var recurring = await storage.GetRecurringJobAsync(jobName, cancellationToken);
        execution ??= await SubjectAsync(storage, jobName, cancellationToken);
        var waiting = execution is null || Waiting.Contains(execution.State);

        if (recurring is { IsPaused: true })
        {
            Add(DiagnosisCheck.Paused, $"The recurring job '{jobName}' is paused: its occurrences create no execution until it is resumed.");
        }

        var queue = execution?.Queue ?? definition?.Options.Queue ?? "default";
        if (waiting && await QueuePauses.IsPausedAsync(storage, queue, cancellationToken))
        {
            Add(DiagnosisCheck.QueuePaused, $"The queue '{queue}' is paused: none of its jobs starts until it is resumed.");
        }

        if (recurring is { LastOccurrence: { } last })
        {
            await CheckLastOccurrenceAsync(storage, jobName, last, definition, Add, cancellationToken);
        }

        await CheckNodesAsync(storage, jobName, definition, Add, cancellationToken);

        if (execution is { } job)
        {
            await CheckExecutionAsync(storage, job, definition, now, waiting, Add, cancellationToken);
        }
        else if (recurring is { IsPaused: false } && TryNext(recurring, now) is { } next)
        {
            Add(DiagnosisCheck.NotDueYet, $"No execution of '{jobName}' is waiting; its next occurrence is at {next:O}.");
        }

        return new JobDiagnosis(jobName, execution?.Id, [.. findings.OrderBy(f => f.Check)]);
    }

    /// <summary>The execution a name-only diagnosis is about: the latest waiting one, else the latest one.</summary>
    private static async Task<JobExecution?> SubjectAsync(IJobStorage storage, string jobName, CancellationToken cancellationToken)
        => (await storage.QueryJobsAsync(new JobQuery { JobName = jobName, States = Waiting, Limit = 1 }, cancellationToken)).Items is [var waiting, ..]
            ? waiting
            : (await storage.QueryJobsAsync(new JobQuery { JobName = jobName, Limit = 1 }, cancellationToken)).Items is [var latest, ..] ? latest : null;

    private static async Task CheckLastOccurrenceAsync(
        IJobStorage storage, string jobName, DateTimeOffset last, JobDefinition? definition, Action<DiagnosisCheck, string> add, CancellationToken cancellationToken)
    {
        // ponytail: looks for the occurrence among the recurring job's 50 latest executions; enough for a diagnosis, not an audit.
        var key = $"{jobName}@{last.UtcDateTime:O}";
        var recent = await storage.QueryJobsAsync(new JobQuery { RecurringJobName = jobName, Limit = 50 }, cancellationToken);
        if (recent.Items.FirstOrDefault(j => j.OccurrenceKey == key) is not { } occurrence)
        {
            add(DiagnosisCheck.Misfired, $"The occurrence of {last:O} has no execution: it was missed while no node was up, and the misfire policy "
                + $"{definition?.Options.MisfirePolicy.ToString() ?? "of the job"} did not catch it up.");
        }
        else if (occurrence.State == JobState.Skipped)
        {
            if (occurrence.Metadata.TryGetValue(Holidays.SkipReasonKey, out var reason))
            {
                add(DiagnosisCheck.Holiday, $"The occurrence of {last:O} was skipped: {reason}.");
            }
            else
            {
                add(DiagnosisCheck.OverlapSkipped, $"The occurrence of {last:O} was skipped: the previous run was still running (overlap policy Skip).");
            }
        }
    }

    private static async Task CheckNodesAsync(IJobStorage storage, string jobName, JobDefinition? definition, Action<DiagnosisCheck, string> add, CancellationToken cancellationToken)
    {
        var live = (await storage.GetNodesAsync(cancellationToken)).Where(n => n.Status == NodeStatus.Active).ToList();
        var roles = definition?.Options.RequiredRoles ?? [];
        if (live.Count == 0)
        {
            add(DiagnosisCheck.NoLiveNode, "No node is alive: no job runs until a worker starts.");
        }
        else if (roles.Count > 0 && !live.Any(n => roles.All(n.Roles.Contains)))
        {
            add(DiagnosisCheck.NoLiveNode, $"'{jobName}' requires the role {string.Join(", ", roles)}, which no live node has.");
        }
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

    private static DateTimeOffset? TryNext(RecurringJob recurring, DateTimeOffset now)
    {
        try
        {
            return CronSchedule.Parse(recurring.Cron, recurring.TimeZone).Next(now);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
