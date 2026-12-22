using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Engine;

/// <summary>The scoped <see cref="IJobScheduler"/>: writes through the scope's <see cref="IJobStorage"/> and records runtime changes in the audit log.</summary>
internal sealed class JobScheduler(
    JobRegistry registry,
    CronlynBuilder options,
    IJobStorage storage,
    TimeProvider timeProvider,
    CronlynActor actor,
    CronlynHostedService engine,
    IServiceProvider services,
    RecurringEngine recurringEngine) : IJobScheduler
{
    /// <summary>Metadata keys the engine reads.</summary>
    internal const string TraceParentKey = "traceparent";
    internal const string TraceStateKey = "tracestate";
    internal const string ChainKey = "cronlyn.chain";
    internal const string CompensationKey = "cronlyn.compensation";

    internal JobRegistry Registry { get; } = registry;

    public Task<JobId> EnqueueAsync<TJob>(object payload, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class
    {
        var definition = Registry.Get<TJob>();
        return StoreAsync(definition, definition.SerializePayload(payload), options, null, cancellationToken);
    }

    public Task<JobId> EnqueueAsync<TJob>(EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob
        => StoreAsync(Registry.Get<TJob>(), null, options, null, cancellationToken);

    public Task<JobId> EnqueueAsync(string jobName, JsonElement? payload = null, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        => StoreAsync(Find(jobName), Raw(jobName, payload), options, null, cancellationToken);

    public Task<JobId> ScheduleAsync<TJob>(object payload, TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class
        => ScheduleAsync<TJob>(payload, timeProvider.GetUtcNow() + delay, options, cancellationToken);

    public Task<JobId> ScheduleAsync<TJob>(object payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class
    {
        var definition = Registry.Get<TJob>();
        return StoreAsync(definition, definition.SerializePayload(payload), options, runAt, cancellationToken);
    }

    public Task<JobId> ScheduleAsync(string jobName, JsonElement? payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        => StoreAsync(Find(jobName), Raw(jobName, payload), options, runAt, cancellationToken);

    public Task<JobId> ScheduleAsync<TJob>(TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob
        => StoreAsync(Registry.Get<TJob>(), null, options, timeProvider.GetUtcNow() + delay, cancellationToken);

    public Task<JobId> ScheduleAsync<TJob>(DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob
        => StoreAsync(Registry.Get<TJob>(), null, options, runAt, cancellationToken);

    public Task<RecurringJobChange> AddOrUpdateRecurringAsync<TJob>(
        string recurringJobName, RecurringSchedule schedule, object? payload = null, CancellationToken cancellationToken = default)
        where TJob : class
    {
        var definition = Registry.Get<TJob>();
        return SaveRecurringAsync(recurringJobName, definition, schedule, payload is null ? null : definition.SerializePayload(payload), cancellationToken);
    }

    public Task<RecurringJobChange> AddOrUpdateRecurringAsync(
        string recurringJobName, string jobName, RecurringSchedule schedule, JsonElement? payload = null, CancellationToken cancellationToken = default)
        => SaveRecurringAsync(recurringJobName, Find(jobName), schedule, Raw(jobName, payload), cancellationToken);

    private async Task<RecurringJobChange> SaveRecurringAsync(string name, JobDefinition job, RecurringSchedule schedule, string? payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ScheduleMath.ValidateName(name);
        ScheduleMath.Validate(name, schedule, options.Calendars.ContainsKey);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var now = timeProvider.GetUtcNow();
            var existing = await storage.GetRecurringJobAsync(name, cancellationToken);
            RecurringJob row;
            if (existing is null)
            {
                row = new RecurringJob
                {
                    Name = name,
                    JobName = job.Name,
                    Schedule = schedule,
                    Payload = payload,
                    Source = RecurringJobSource.Runtime,
                    CreatedAt = now,
                    UpdatedAt = now,
                    UpdatedBy = actor.Name,
                    NextDueAt = ScheduleMath.Next(name, schedule, now),
                };
            }
            else if (existing.JobName != job.Name)
            {
                throw new CronlynException(
                    CronlynErrorCodes.RecurringConflict,
                    $"The recurring job '{name}' already runs the job '{existing.JobName}', not '{job.Name}'.",
                    "Choose another recurring job name, or remove the existing one first.");
            }
            else if (existing.Schedule == schedule && existing.Payload == payload)
            {
                return RecurringJobChange.Unchanged;
            }
            else
            {
                // A change of timing restarts the schedule at the change; any other change keeps the cursor.
                var restart = !ScheduleMath.SameTiming(existing.Schedule, schedule);
                row = existing with
                {
                    Schedule = schedule,
                    Payload = payload,
                    UpdatedAt = now,
                    UpdatedBy = actor.Name,
                    OccurrenceCount = restart ? 0 : existing.OccurrenceCount,
                };
                row = row with { NextDueAt = restart ? ScheduleMath.Next(name, schedule, now) : RecurringEngine.KeepCursor(row) };
            }

            if (await storage.SaveRecurringJobAsync(
                new RecurringJobWrite { Job = row, ExpectedRevision = existing?.Revision ?? 0, ExpectedLastOccurrence = existing?.LastOccurrence }, cancellationToken))
            {
                await AuditAsync(
                    existing is null ? "schedule-recurring" : "update-schedule",
                    name,
                    new JsonObject
                    {
                        ["jobName"] = job.Name,
                        ["schedule"] = JsonNode.Parse(ScheduleMath.ToJson(schedule)),
                        ["payload"] = payload is null ? null : JsonNode.Parse(payload),
                    },
                    cancellationToken);
                engine.Wake();
                return existing is null ? RecurringJobChange.Created : RecurringJobChange.Updated;
            }
        }

        throw new InvalidOperationException($"The recurring job '{name}' kept changing; try again.");
    }

    public async Task<bool> RemoveRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default)
    {
        if (await storage.GetRecurringJobAsync(recurringJobName, cancellationToken) is not { } row)
        {
            return false;
        }

        if (row.Source != RecurringJobSource.Runtime)
        {
            throw new CronlynException(
                CronlynErrorCodes.RecurringDeclared,
                $"The recurring job '{recurringJobName}' is declared in {row.Source.ToString().ToLowerInvariant()}: the next start would bring it back.",
                "Delete its declaration (RunOn in code, or the configuration entry), or pause it.");
        }

        var removed = await storage.RemoveRecurringJobAsync(recurringJobName, null, cancellationToken);
        if (removed)
        {
            await AuditAsync("remove-recurring", recurringJobName, null, cancellationToken);
        }

        return removed;
    }

    public Task<RecurringJob?> GetRecurringJobAsync(string recurringJobName, CancellationToken cancellationToken = default)
        => storage.GetRecurringJobAsync(recurringJobName, cancellationToken);

    public Task<Page<RecurringJob>> QueryRecurringJobsAsync(string? jobName = null, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MaxPage)
        {
            throw InvalidRequest($"The limit must be between 1 and {MaxPage}; it is {limit}.", $"Pass a limit between 1 and {MaxPage}, and follow NextCursor for the next pages.");
        }

        return storage.QueryRecurringJobsAsync(jobName, cursor, limit, cancellationToken);
    }

    public Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(
        string recurringJobName, string jobName, RecurringSchedule schedule, int count = 5, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ScheduleMath.ValidateName(recurringJobName);
        ScheduleMath.Validate(recurringJobName, schedule, options.Calendars.ContainsKey);
        var first = ScheduleMath.Next(recurringJobName, schedule, timeProvider.GetUtcNow());
        return recurringEngine.PreviewAsync(recurringJobName, Find(jobName), schedule, first, 0, count, cancellationToken);
    }

    public async Task PauseRecurringAsync(string recurringJobName, string? reason = null, CancellationToken cancellationToken = default)
    {
        CheckPauseReason(reason);
        await ChangeRecurringAsync(
            recurringJobName, (row, now) => row with { IsPaused = true, PauseReason = reason, PausedBy = actor.Name, PausedAt = now }, cancellationToken);
        await AuditAsync("pause", recurringJobName, reason is null ? null : new JsonObject { ["reason"] = reason }, cancellationToken);
    }

    /// <summary>The longest pause reason, in characters.</summary>
    internal const int MaxPauseReason = 500;

    private static void CheckPauseReason(string? reason)
    {
        if (reason?.Length > MaxPauseReason)
        {
            throw InvalidRequest(
                $"The pause reason has {reason.Length} characters; at most {MaxPauseReason} are kept.",
                $"Shorten the reason to {MaxPauseReason} characters, or link to a ticket that tells the rest.");
        }
    }

    public async Task ResumeRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default)
    {
        // The occurrences missed while paused are not caught up: the next one is the first after now.
        await ChangeRecurringAsync(
            recurringJobName,
            (row, now) => row with
            {
                IsPaused = false,
                PauseReason = null,
                PausedBy = null,
                PausedAt = null,
                NextDueAt = row.NextDueAt > now || row.OccurrenceCount >= row.Schedule.MaxOccurrences
                    ? row.NextDueAt
                    : ScheduleMath.Next(row.Name, row.Schedule, now),
            },
            cancellationToken);
        await AuditAsync("resume", recurringJobName, null, cancellationToken);
        engine.Wake();
    }

    public async Task<JobId> TriggerRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default)
    {
        var recurring = await storage.GetRecurringJobAsync(recurringJobName, cancellationToken) ?? throw RecurringNotFound(recurringJobName);
        var job = await EnqueueFilters.ApplyAsync(
            services, CreateJob(Find(recurring.JobName), recurring.Payload, null, options, timeProvider) with { RecurringJobName = recurringJobName }, cancellationToken);
        var id = (await storage.EnqueueAsync(job, cancellationToken)).Id;
        engine.Wake();
        await AuditAsync("trigger", recurringJobName, new JsonObject { ["jobId"] = id.ToString() }, cancellationToken);
        return id;
    }

    public async Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string recurringJobName, int count = 5, CancellationToken cancellationToken = default)
    {
        var row = await storage.GetRecurringJobAsync(recurringJobName, cancellationToken) ?? throw RecurringNotFound(recurringJobName);
        var paused = row.IsPaused && !(row.OccurrenceCount >= row.Schedule.MaxOccurrences);
        var first = paused ? ScheduleMath.Next(row.Name, row.Schedule, timeProvider.GetUtcNow()) : row.NextDueAt;
        // The stored next occurrence steps from the last one, as the node does: one a daylight saving gap moved is followed by its intended local time.
        return await recurringEngine.PreviewAsync(
            row.Name, Registry.Find(row.JobName), row.Schedule, first, row.OccurrenceCount, count, cancellationToken, previous: paused ? null : row.LastOccurrence);
    }

    public Task<JobDiagnosis> DiagnoseAsync(string jobName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);
        return JobDiagnoser.DiagnoseAsync(storage, Registry, timeProvider.GetUtcNow(), jobName, null, cancellationToken);
    }

    public async Task<JobDiagnosis?> DiagnoseAsync(JobId jobId, CancellationToken cancellationToken = default)
        => await storage.GetJobAsync(jobId, cancellationToken) is { } job
            ? await JobDiagnoser.DiagnoseAsync(storage, Registry, timeProvider.GetUtcNow(), job.JobName, job, cancellationToken)
            : null;

    public async Task<BackfillResult> BackfillAsync(string recurringJobName, DateTimeOffset first, DateTimeOffset last, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        var name = recurringJobName;
        var recurring = await storage.GetRecurringJobAsync(name, cancellationToken) ?? throw RecurringNotFound(name);
        if (recurring.Schedule.AfterCompletion)
        {
            throw new CronlynException(
                CronlynErrorCodes.ScheduleInvalid,
                $"Cannot backfill '{name}': its schedule is measured from the end of the previous run, so it has no past occurrences.",
                "Trigger it instead, or backfill a recurring job with a cron or a fixed interval.");
        }

        var definition = Find(recurring.JobName);
        var now = timeProvider.GetUtcNow();
        if (last > now || first > last)
        {
            throw new CronlynException(
                CronlynErrorCodes.BackfillRange,
                $"Cannot backfill '{name}' from {first:O} to {last:O}: the range must end at or before now ({now:O}) and start at or before its end.",
                "Pass a range in the past, its first occurrence before its last.");
        }

        // An interval without a start time steps on the slots of the runs a node creates, before and after an anchor at its intended local time:
        // the last occurrence (else the creation), unless a daylight saving gap moved it (02:15 run at 03:00), then the next occurrence.
        var schedule = recurring.Schedule;
        Func<DateTimeOffset, DateTimeOffset?> next = after => ScheduleMath.Next(name, schedule, after);
        if (schedule is { Interval: { } interval, StartAt: null })
        {
            var zone = CronSchedule.FindZone(schedule.TimeZone);
            var anchor = recurring is { LastOccurrence: { } previous, NextDueAt: { } due } && ScheduleMath.Step(previous, interval, zone, 1) != due
                ? due
                : recurring.LastOccurrence ?? recurring.CreatedAt;
            next = after => ScheduleMath.NextSlot(anchor, interval, zone, after) is var slot && !(slot > schedule.EndAt) ? slot : null;
        }

        var occurrences = new List<DateTimeOffset>();
        for (var at = next(first.AddTicks(-1)); at is { } o && o <= last && occurrences.Count <= MaxBackfill; at = next(o))
        {
            occurrences.Add(o);
        }

        if (occurrences.Count > MaxBackfill)
        {
            throw new CronlynException(
                CronlynErrorCodes.BackfillRange,
                $"Cannot backfill '{name}' from {first:O} to {last:O}: the range has more than {MaxBackfill} occurrences.",
                $"Split the range into backfills of at most {MaxBackfill} occurrences.");
        }

        if (dryRun)
        {
            return new BackfillResult(occurrences, 0);
        }

        // Past occurrences are not postponed: only the skip calendars apply.
        var calendars = recurringEngine.CalendarsOf(definition, schedule.TimeZone, schedule.SkipOn, null) with { Postpone = [] };
        var cache = recurringEngine.NewHolidayCache();
        var created = 0;
        foreach (var occurrence in occurrences)
        {
            var outcome = await RecurringEngine.EvaluateAsync(calendars, occurrence, cache, null, null, cancellationToken);
            var job = await EnqueueFilters.ApplyToOccurrenceAsync(services, recurringEngine.CreateOccurrence(definition, recurring, occurrence, null, outcome, pending: false), cancellationToken);
            var result = await storage.EnqueueAsync(job, cancellationToken);
            engine.Throughput.CountCreated(job, result);
            if (result.Created)
            {
                created++;
            }
        }

        engine.Wake();
        await AuditAsync(
            "backfill", name, new JsonObject { ["from"] = first.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ["to"] = last.ToString("O", System.Globalization.CultureInfo.InvariantCulture) },
            cancellationToken, $"{created} of {occurrences.Count} occurrences created");
        return new BackfillResult(occurrences, created);
    }

    /// <summary>The most occurrences one backfill creates.</summary>
    internal const int MaxBackfill = 1000;

    public async Task PauseQueueAsync(string queue, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        CheckPauseReason(reason);
        await QueuePauses.PauseAsync(storage, queue, reason, actor.Name, timeProvider.GetUtcNow(), cancellationToken);
        engine.ForgetQueuePauses();
        await AuditAsync("pause-queue", queue, reason is null ? null : new JsonObject { ["reason"] = reason }, cancellationToken);
    }

    public async Task ResumeQueueAsync(string queue, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        await QueuePauses.ResumeAsync(storage, queue, cancellationToken);
        engine.ForgetQueuePauses();
        await AuditAsync("resume-queue", queue, null, cancellationToken);
        engine.Wake();
    }

    public async Task<IReadOnlyList<QueueStatus>> GetQueuesAsync(CancellationToken cancellationToken = default)
    {
        var queues = new List<QueueStatus>();
        foreach (var queue in QueuePauses.Known(options, Registry))
        {
            queues.Add(await QueuePauses.GetAsync(storage, queue, cancellationToken));
        }

        return queues;
    }

    public Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken = default) => storage.GetNodesAsync(cancellationToken);

    public Task<SchedulerHealth> GetHealthAsync(CancellationToken cancellationToken = default)
        => HealthReader.ReadAsync(storage, Registry, options, services.GetRequiredService<SecretRedactor>(), timeProvider.GetUtcNow(), cancellationToken);

    public async Task<bool> UpdateAsync(JobId jobId, DateTimeOffset? runAt = null, JsonElement? payload = null, CancellationToken cancellationToken = default)
    {
        var job = await storage.GetJobAsync(jobId, cancellationToken);
        var json = job is null || payload is null ? null : Raw(job.JobName, payload);
        var updated = job is { State: JobState.Scheduled or JobState.Enqueued }
            && (runAt is null && json is null
                || await storage.UpdatePendingJobAsync(
                    jobId, runAt, json, Registry.Find(job.JobName)?.Options.PayloadVersion ?? 1, timeProvider.GetUtcNow(), cancellationToken));
        var arguments = new JsonObject { ["runAt"] = runAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) };
        if (json is not null)
        {
            arguments["payload"] = JsonNode.Parse(json);
        }

        await AuditAsync("update", jobId.ToString(), arguments, cancellationToken, updated ? "updated" : job is null ? "not found" : $"not pending ({job.State})", updated);
        if (updated)
        {
            engine.Wake();
        }

        return updated;
    }

    public async Task<JobExecution?> WaitForCompletionAsync(JobId jobId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = timeProvider.GetUtcNow() + timeout;
        while (true)
        {
            // Read before the storage, so an attempt that ends meanwhile still wakes the wait.
            var attemptEnded = engine.AttemptEnded;
            var job = await storage.GetJobAsync(jobId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            if (job is null || IsFinished(job.State) || now >= deadline)
            {
                return job;
            }

            // A job run by this node wakes the wait as soon as its attempt ends; one run by another node is seen at the next read.
            using var delay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var poll = PollAsync(deadline - now, delay.Token);

            // A clock that moves while the timer is armed leaves it due after the deadline, where a test clock stopped at the deadline never
            // fires it: arm it again from a fresh read. Once only, as a real clock always moves a little and would otherwise re-arm forever.
            var moved = timeProvider.GetUtcNow();
            if (moved != now)
            {
                poll = moved >= deadline ? Task.CompletedTask : PollAsync(deadline - moved, delay.Token);
            }

            await Task.WhenAny(attemptEnded, poll);
            await delay.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }

        Task PollAsync(TimeSpan left, CancellationToken token) => Task.Delay(left < PollInterval ? left : PollInterval, timeProvider, token);
    }

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>True for the states a job never leaves on its own.</summary>
    internal static bool IsFinished(JobState state)
        => state is JobState.Succeeded or JobState.Skipped or JobState.Expired or JobState.Cancelled or JobState.DeadLettered;

    public async Task<CancelResult> CancelAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        var result = await storage.RequestCancellationAsync(jobId, timeProvider.GetUtcNow(), cancellationToken);
        if (result == CancelResult.Requested)
        {
            engine.CancelLocal(jobId);
        }
        else if (result == CancelResult.Cancelled)
        {
            await RaiseCancelledAsync(jobId, cancellationToken);
        }

        await AuditAsync("cancel", jobId.ToString(), null, cancellationToken, result.ToString(), result is CancelResult.Cancelled or CancelResult.Requested);
        return result;
    }

    public async Task<bool> RetryAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        var replayed = await storage.ReplayAsync(jobId, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync("retry", jobId.ToString(), null, cancellationToken, replayed ? "replayed" : "not replayable", replayed);
        if (replayed)
        {
            engine.Wake();
        }

        return replayed;
    }

    public async Task<bool> DeleteAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        var deleted = await storage.DeleteJobAsync(jobId, cancellationToken);
        engine.CancelLocal(jobId);
        await AuditAsync("delete", jobId.ToString(), null, cancellationToken, deleted ? "deleted" : "not found", deleted);
        return deleted;
    }

    public Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken = default) => storage.GetJobAsync(jobId, cancellationToken);

    public Task<Page<JobExecution>> QueryJobsAsync(JobFilter filter, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (limit is < 1 or > MaxPage)
        {
            throw InvalidRequest($"The limit must be between 1 and {MaxPage}; it is {limit}.", $"Pass a limit between 1 and {MaxPage}, and follow NextCursor for the next pages.");
        }

        return storage.QueryJobsAsync(ToQuery(filter, null) with { Cursor = cursor, Limit = limit }, cancellationToken);
    }

    public Task<IReadOnlyList<ThroughputBucket>> GetThroughputAsync(ThroughputRange range, CancellationToken cancellationToken = default)
        => engine.Throughput.ReadAsync(storage, range, timeProvider.GetUtcNow(), cancellationToken);

    public async Task WaitUntilIdleAsync(CancellationToken cancellationToken = default)
    {
        await engine.WaitUntilIdleAsync(null, cancellationToken);
        await engine.Events.WaitUntilIdleAsync(cancellationToken);
    }

    public JobChain Chain() => new(EnqueueChainAsync);

    private async Task<JobId> EnqueueChainAsync(JobChain chain, CancellationToken cancellationToken)
    {
        if (chain.Steps.Count == 0)
        {
            throw new InvalidOperationException("A chain needs at least one step: call Then<TJob>(payload).");
        }

        var definitions = chain.Steps.Select(s => Registry.Find(s.JobType)
            ?? throw new InvalidOperationException($"{s.JobType.Name} is not registered. Call cronlyn.{JobRegistry.RegistrationMethodName(s.JobType)}().")).ToList();
        var first = chain.Steps[0];
        var job = CreateJob(definitions[0], first.HasPayload ? definitions[0].SerializePayload(first.Payload) : null, null, options, timeProvider);

        var rest = new JsonArray();
        for (var i = 1; i < chain.Steps.Count; i++)
        {
            var step = new JsonObject { ["job"] = definitions[i].Name };
            if (chain.Steps[i].HasPayload)
            {
                step["payload"] = definitions[i].SerializePayload(chain.Steps[i].Payload);
            }

            if (chain.Steps[i].Compensation is { } compensation)
            {
                step["compensation"] = (Registry.Find(compensation) ?? throw new InvalidOperationException($"{compensation.Name} is not registered.")).Name;
            }

            rest.Add((JsonNode)step);
        }

        var metadata = new Dictionary<string, string>(job.Metadata, StringComparer.Ordinal);
        if (rest.Count > 0)
        {
            metadata[ChainKey] = rest.ToJsonString();
        }

        if (first.Compensation is { } firstCompensation)
        {
            metadata[CompensationKey] = (Registry.Find(firstCompensation) ?? throw new InvalidOperationException($"{firstCompensation.Name} is not registered.")).Name;
        }

        var id = (await storage.EnqueueAsync(await EnqueueFilters.ApplyAsync(services, job with { Metadata = metadata }, cancellationToken), cancellationToken)).Id;
        engine.Wake();
        return id;
    }

    /// <summary>Builds a job to insert from its definition: queue, time-to-live, roles, payload version, concurrency key, idempotency window and the current trace.</summary>
    internal static NewJob CreateJob(JobDefinition definition, string? payload, EnqueueOptions? enqueue, CronlynBuilder cronlyn, TimeProvider timeProvider, DateTimeOffset? runAt = null)
    {
        if (enqueue is { Debounce: true, IdempotencyKey: null })
        {
            throw new CronlynException(
                CronlynErrorCodes.InvalidRequest,
                $"Debounce needs an idempotency key: the call to enqueue '{definition.Name}' has none.",
                "Set EnqueueOptions.IdempotencyKey to the key the debounced calls share, for example the id of the document they change.");
        }

        var now = timeProvider.GetUtcNow();
        var due = runAt is { } at && at > now ? at : now;
        var timeToLive = enqueue?.TimeToLive ?? definition.Options.TimeToLive;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Activity.Current is { Id: { } traceParent } current)
        {
            metadata[TraceParentKey] = traceParent;
            if (current.TraceStateString is { } traceState)
            {
                metadata[TraceStateKey] = traceState;
            }
        }

        return new NewJob
        {
            Id = JobId.New(timeProvider),
            JobName = definition.Name,
            State = due > now ? JobState.Scheduled : JobState.Enqueued,
            Queue = enqueue?.Queue ?? definition.Options.Queue ?? "default",
            Payload = payload,
            PayloadVersion = definition.Options.PayloadVersion,
            CreatedAt = now,
            DueAt = due,
            ExpiresAt = timeToLive is { } ttl ? due + ttl : null,
            IdempotencyKey = enqueue?.IdempotencyKey,
            Tenant = enqueue?.Tenant is { } tenant ? (string.IsNullOrWhiteSpace(tenant) ? throw new ArgumentException("A tenant cannot be empty.", nameof(enqueue)) : tenant) : null,
            IdempotencyWindowStart = enqueue?.IdempotencyKey is null ? null : now - cronlyn.IdempotencyWindow,
            Debounce = enqueue?.Debounce == true,
            ConcurrencyKey = definition.Options.ConcurrencyKeySelector is { } selector
                ? selector(payload is null || definition.PayloadTypeInfo is null ? null : JsonSerializer.Deserialize(payload, definition.PayloadTypeInfo))
                : null,
            RequiredRoles = [.. definition.Options.RequiredRoles],
            Tags = enqueue?.ReservedTags is { } reserved
                ? new Dictionary<string, string>((JobTags.Validate(definition.Name, enqueue.Tags) ?? NewJob.Empty).Concat(reserved), StringComparer.Ordinal)
                : JobTags.Validate(definition.Name, enqueue?.Tags) ?? NewJob.Empty,
            Metadata = metadata,
        };
    }

    /// <summary>Stores several jobs atomically (all or none) through <see cref="IJobStorage.EnqueueBatchAsync"/>; returns their results (id, and whether it is new), in order.</summary>
    internal async Task<IReadOnlyList<EnqueueResult>> EnqueueBatchAsync(
        IReadOnlyList<(JobDefinition Definition, string? Payload, EnqueueOptions? Options)> jobs, CancellationToken cancellationToken)
    {
        var cache = recurringEngine.NewHolidayCache();
        var created = new List<NewJob>(jobs.Count);
        foreach (var (definition, payload, enqueue) in jobs)
        {
            var job = await WithCalendarsAsync(CreateJob(definition, payload, enqueue, options, timeProvider), definition, enqueue, cache, cancellationToken);
            created.Add(await EnqueueFilters.ApplyAsync(services, job, cancellationToken));
        }

        return await StoreBatchAsync(created, cancellationToken);
    }

    public async Task<IReadOnlyList<JobId>> EnqueueManyAsync(IReadOnlyList<JobRequest> jobs, CancellationToken cancellationToken = default)
        => [.. (await EnqueueManyCoreAsync(jobs, cancellationToken)).Select(r => r.Id)];

    /// <summary>The largest batch of <see cref="EnqueueManyAsync"/>: the bound of a backfill.</summary>
    internal const int MaxBatch = MaxBackfill;

    /// <summary>
    /// <see cref="EnqueueManyAsync"/>, with whether each job was created (false: its idempotency key was already stored). Every request is
    /// checked as <see cref="EnqueueAsync(string, JsonElement?, EnqueueOptions?, CancellationToken)"/> checks it before any is stored; an error
    /// names the request's index.
    /// </summary>
    internal async Task<IReadOnlyList<EnqueueResult>> EnqueueManyCoreAsync(IReadOnlyList<JobRequest> jobs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.Count is 0 or > MaxBatch)
        {
            throw InvalidRequest(
                $"A batch holds 1 to {MaxBatch} jobs; this one has {jobs.Count}.",
                $"Send between 1 and {MaxBatch} jobs, and split a larger import into several batches.");
        }

        var cache = recurringEngine.NewHolidayCache();
        var created = new List<NewJob>(jobs.Count);
        for (var i = 0; i < jobs.Count; i++)
        {
            NewJob job;
            try
            {
                var request = jobs[i] ?? throw new ArgumentException("A job request cannot be null.", nameof(jobs));
                var (name, payload) = request.Resolve(Registry);
                var definition = Find(name);
                payload = request.JobType is null ? Raw(name, request.Payload) : payload;
                job = await WithCalendarsAsync(
                    CreateJob(definition, payload, request.Options, options, timeProvider, request.RunAt), definition, request.Options, cache, cancellationToken);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or CronlynException)
            {
                var cronlyn = e as CronlynException;
                throw new CronlynException(
                    cronlyn?.Code ?? CronlynErrorCodes.InvalidRequest,
                    $"jobs[{i}]: {e.Message}",
                    cronlyn?.Fix ?? "Fix this job and send the batch again: no job of the batch was stored.",
                    e);
            }

            created.Add(await EnqueueFilters.ApplyAsync(services, job, cancellationToken));
        }

        return await StoreBatchAsync(created, cancellationToken);
    }

    /// <summary>Stores built jobs in one transaction, counts them and wakes the engine.</summary>
    private async Task<IReadOnlyList<EnqueueResult>> StoreBatchAsync(List<NewJob> created, CancellationToken cancellationToken)
    {
        var results = await storage.EnqueueBatchAsync(created, cancellationToken);
        for (var i = 0; i < created.Count; i++)
        {
            engine.Throughput.CountCreated(created[i], results[i]);
        }

        engine.Wake();
        return results;
    }

    private async Task<JobId> StoreAsync(JobDefinition definition, string? payload, EnqueueOptions? enqueue, DateTimeOffset? runAt, CancellationToken cancellationToken)
    {
        var job = await BuildAsync(definition, payload, enqueue, runAt, cancellationToken);
        var result = await storage.EnqueueAsync(job, cancellationToken);
        engine.Throughput.CountCreated(job, result);
        engine.Wake();
        return result.Id;
    }

    /// <summary>
    /// Adds a job to the DbContext the storage shares with the application, for its SaveChanges to store. Nothing wakes the engine: when that
    /// happens is not known here, so a node finds the job at its next poll, within a second.
    /// </summary>
    internal async Task<JobId> AddAsync(JobDefinition definition, string? payload, EnqueueOptions? enqueue, CancellationToken cancellationToken)
    {
        var job = await BuildAsync(definition, payload, enqueue, null, cancellationToken);
        storage.Add(job);
        return job.Id;
    }

    /// <summary>The job to store: its options checked, its calendars and the enqueue filters applied.</summary>
    private async Task<NewJob> BuildAsync(JobDefinition definition, string? payload, EnqueueOptions? enqueue, DateTimeOffset? runAt, CancellationToken cancellationToken)
    {
        var job = await WithCalendarsAsync(
            CreateJob(definition, payload, enqueue, options, timeProvider, runAt), definition, enqueue, recurringEngine.NewHolidayCache(), cancellationToken);
        return await EnqueueFilters.ApplyAsync(services, job, cancellationToken);
    }

    // A job cancelled before it started: the caller raises the event (a running job's is raised by the node that ran it).
    private async Task RaiseCancelledAsync(JobId jobId, CancellationToken cancellationToken)
    {
        engine.Throughput.Count(JobState.Cancelled, timeProvider.GetUtcNow());
        if (engine.Events.HasHandlers && await storage.GetJobAsync(jobId, cancellationToken) is { } job)
        {
            engine.Events.Raise(JobEvents.From(job, JobEventKind.Cancelled, job.FinishedAt ?? timeProvider.GetUtcNow(), 0));
        }
    }

    /// <summary>Applies the calendars of a one-off job (its job type's and the call's) at enqueue: skipped, postponed, or unchanged.</summary>
    private async Task<NewJob> WithCalendarsAsync(NewJob job, JobDefinition definition, EnqueueOptions? enqueue, HolidayCache cache, CancellationToken cancellationToken)
    {
        CalendarSet calendars;
        try
        {
            calendars = recurringEngine.CalendarsOf(definition, null, enqueue?.SkipOn, enqueue?.PostponeOn);
        }
        catch (UnknownCalendarException exception)
        {
            throw new CronlynException(
                CronlynErrorCodes.ScheduleInvalid,
                $"The call to enqueue '{definition.Name}' names the calendar '{exception.Calendar}', which is not added on this node.",
                $"Call cronlyn.AddCalendar(\"{exception.Calendar}\", ...), or fix the name.",
                exception);
        }

        if (calendars.IsEmpty)
        {
            return job;
        }

        try
        {
            var outcome = await RecurringEngine.EvaluateAsync(calendars, job.DueAt, cache, null, null, cancellationToken);
            return recurringEngine.Apply(job, outcome, enqueue?.SkipOn, enqueue?.PostponeOn);
        }
        catch (HolidayProviderException exception) when (exception.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception.InnerException);
            throw;
        }
    }

    /// <summary>Changes a recurring job's definition with a compare-and-set, retried when another change overtook the read.</summary>
    private async Task ChangeRecurringAsync(string name, Func<RecurringJob, DateTimeOffset, RecurringJob> change, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var row = await storage.GetRecurringJobAsync(name, cancellationToken) ?? throw RecurringNotFound(name);
            var now = timeProvider.GetUtcNow();
            var changed = change(row, now) with { UpdatedAt = now, UpdatedBy = actor.Name };
            if (await storage.SaveRecurringJobAsync(
                new RecurringJobWrite { Job = changed, ExpectedRevision = row.Revision, ExpectedLastOccurrence = row.LastOccurrence }, cancellationToken))
            {
                return;
            }
        }

        throw new InvalidOperationException($"The recurring job '{name}' kept changing; try again.");
    }

    private const int MaxAttempts = 10;

    private static CronlynException RecurringNotFound(string name)
        => new(CronlynErrorCodes.NotFound, $"No recurring job is named '{name}'.", "List the recurring jobs with QueryRecurringJobsAsync, and check the name.");

    private Task AuditAsync(string action, string target, JsonObject? arguments, CancellationToken cancellationToken, string? result = null, bool succeeded = true)
        => storage.AppendAuditAsync(new AuditEntry
        {
            Timestamp = timeProvider.GetUtcNow(),
            Actor = actor.Name,
            Source = actor.Source,
            Action = action,
            Target = target,
            Arguments = arguments?.ToJsonString(),
            Result = result,
            Succeeded = succeeded,
        }, cancellationToken);

    private JobDefinition Find(string jobName) => Registry.Find(jobName)
        ?? throw new ArgumentException($"No job is registered with the name '{jobName}'.", nameof(jobName));

    /// <summary>The raw JSON of a payload passed by name, checked against the job's payload type.</summary>
    private string? Raw(string jobName, JsonElement? payload)
    {
        var definition = Find(jobName);
        if (payload is not { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } element || definition.PayloadTypeInfo is null)
        {
            return null;
        }

        var json = element.GetRawText();
        JsonSerializer.Deserialize(json, definition.PayloadTypeInfo); // throws JsonException when the payload does not match the job's type
        return json;
    }

    /// <summary>The largest page <see cref="QueryJobsAsync"/> reads, and the page size of the bulk calls' walk.</summary>
    internal const int MaxPage = 500;

    /// <summary>The states <see cref="RetryAsync"/> accepts.</summary>
    internal static readonly JobState[] Replayable = [JobState.DeadLettered, JobState.Cancelled, JobState.Expired, JobState.Skipped];

    internal static readonly JobState[] Cancellable = [JobState.Scheduled, JobState.Enqueued, JobState.Running];

    public async Task<int> RetryManyAsync(JobFilter filter, CancellationToken cancellationToken = default)
    {
        var replayed = await ChangeManyAsync(filter, "retry", Replayable, [JobState.DeadLettered], async job =>
            await storage.ReplayAsync(job.Id, timeProvider.GetUtcNow(), cancellationToken) ? "replayed" : null, cancellationToken);
        if (replayed > 0)
        {
            engine.Wake();
        }

        return replayed;
    }

    public Task<int> CancelManyAsync(JobFilter filter, CancellationToken cancellationToken = default)
        => ChangeManyAsync(filter, "cancel", Cancellable, Cancellable, async job =>
        {
            var result = await storage.RequestCancellationAsync(job.Id, timeProvider.GetUtcNow(), cancellationToken);
            if (result == CancelResult.Requested)
            {
                engine.CancelLocal(job.Id);
            }
            else if (result == CancelResult.Cancelled)
            {
                await RaiseCancelledAsync(job.Id, cancellationToken);
            }

            return result is CancelResult.Cancelled or CancelResult.Requested ? result.ToString() : null;
        }, cancellationToken);

    public Task<int> DeleteManyAsync(JobFilter filter, CancellationToken cancellationToken = default)
        => ChangeManyAsync(filter, "delete", null, null, async job =>
        {
            var deleted = await storage.DeleteJobAsync(job.Id, cancellationToken);
            engine.CancelLocal(job.Id);
            return deleted ? "deleted" : null;
        }, cancellationToken);

    /// <summary>
    /// Changes every job that matches <paramref name="filter"/> (in <paramref name="states"/> when the filter has no state), oldest first, a page
    /// at a time. The cursor is keyset (creation time, id) and <c>CreatedBefore</c> is pinned to the call, so a job changed once is behind the
    /// cursor and never changed again, and a job created meanwhile is left out. <paramref name="change"/> returns the audit result of a job it
    /// changed, or null for one someone else changed meanwhile (skipped, not counted, not audited).
    /// </summary>
    private async Task<int> ChangeManyAsync(
        JobFilter filter, string action, JobState[]? allowed, JobState[]? states, Func<JobExecution, Task<string?>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.IsEmpty)
        {
            throw InvalidRequest(
                $"A bulk {action} needs at least one criterion in its filter.",
                "Set JobName, State, Queue, NodeId, RecurringJobName or a creation range: changing every job has to be spelled out.");
        }

        if (filter.State is { } state && allowed is not null && !allowed.Contains(state))
        {
            throw InvalidRequest($"A bulk {action} does not apply to {state} jobs.", $"Use one of these states, or none: {string.Join(", ", allowed)}.");
        }

        // One tick past the call: under a fake clock, jobs created at the same instant as the call are included.
        var pinned = timeProvider.GetUtcNow().AddTicks(1);
        var query = ToQuery(filter, states) with
        {
            CreatedBefore = filter.CreatedBefore is { } before && before < pinned ? before : pinned,
            OldestFirst = true,
            Limit = MaxPage,
        };
        var changed = 0;
        string? cursor = null;
        do
        {
            var page = await storage.QueryJobsAsync(query with { Cursor = cursor }, cancellationToken);
            foreach (var job in page.Items)
            {
                if (await change(job) is { } result)
                {
                    changed++;
                    await AuditAsync(action, job.Id.ToString(), null, cancellationToken, result);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return changed;
    }

    /// <summary>The storage query of <paramref name="filter"/>; <paramref name="states"/> applies when the filter has no state.</summary>
    internal static JobQuery ToQuery(JobFilter filter, IReadOnlyCollection<JobState>? states) => new()
    {
        JobName = filter.JobName,
        States = filter.State is { } state ? [state] : states,
        Queue = filter.Queue,
        NodeId = filter.NodeId,
        RecurringJobName = filter.RecurringJobName,
        CreatedAtOrAfter = filter.CreatedAtOrAfter,
        CreatedBefore = filter.CreatedBefore,
        Tags = filter.Tags is { Count: > 0 } tags ? tags : null,
    };

    private static CronlynException InvalidRequest(string message, string fix) => new(CronlynErrorCodes.InvalidRequest, message, fix);
}
