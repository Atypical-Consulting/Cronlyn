using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Storage;

namespace Cronlyn.Engine;

/// <summary>The scoped <see cref="IJobScheduler"/>: writes through the scope's <see cref="IJobStorage"/> and records runtime changes in the audit log.</summary>
internal sealed class JobScheduler(
    JobRegistry registry,
    CronlynBuilder options,
    IJobStorage storage,
    TimeProvider timeProvider,
    CronlynActor actor,
    CronlynHostedService engine) : IJobScheduler
{
    /// <summary>Metadata keys the engine reads.</summary>
    internal const string TraceParentKey = "traceparent";
    internal const string TraceStateKey = "tracestate";
    internal const string ChainKey = "cronlyn.chain";
    internal const string CompensationKey = "cronlyn.compensation";

    public JobRegistry Registry { get; } = registry;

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

    public async Task ScheduleRecurringAsync(string jobName, string cron, string? timeZone = null, JsonElement? payload = null, CancellationToken cancellationToken = default)
    {
        Find(jobName);
        CronSchedule.Parse(cron, timeZone);
        var now = timeProvider.GetUtcNow();
        var updated = await storage.UpdateRecurringJobAsync(
            new RecurringJobUpdate { Name = jobName, Cron = cron, TimeZone = timeZone, Now = now, UpdatedBy = actor.Name },
            cancellationToken);
        if (!updated)
        {
            await storage.SeedRecurringJobAsync(
                new RecurringJobSeed { Name = jobName, Cron = cron, TimeZone = timeZone, Payload = Raw(jobName, payload), Now = now },
                cancellationToken);
        }

        await AuditAsync("schedule-recurring", jobName, new JsonObject { ["cron"] = cron, ["timeZone"] = timeZone }, cancellationToken);
    }

    public async Task PauseRecurringAsync(string name, CancellationToken cancellationToken = default)
    {
        await UpdateRecurringAsync(new RecurringJobUpdate { Name = name, IsPaused = true, Now = timeProvider.GetUtcNow(), UpdatedBy = actor.Name }, cancellationToken);
        await AuditAsync("pause", name, null, cancellationToken);
    }

    public async Task ResumeRecurringAsync(string name, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        await UpdateRecurringAsync(new RecurringJobUpdate { Name = name, IsPaused = false, LastOccurrence = now, Now = now, UpdatedBy = actor.Name }, cancellationToken);
        await AuditAsync("resume", name, null, cancellationToken);
    }

    public async Task<JobId> TriggerRecurringAsync(string name, CancellationToken cancellationToken = default)
    {
        var recurring = await storage.GetRecurringJobAsync(name, cancellationToken)
            ?? throw new InvalidOperationException($"No recurring job is named '{name}'.");
        var job = CreateJob(Find(name), recurring.Payload, null, options, timeProvider) with { RecurringJobName = name };
        var id = (await storage.EnqueueAsync(job, cancellationToken)).Id;
        engine.Wake();
        await AuditAsync("trigger", name, new JsonObject { ["jobId"] = id.ToString() }, cancellationToken);
        return id;
    }

    public async Task UpdateRecurringAsync(string name, string? cron = null, string? timeZone = null, CancellationToken cancellationToken = default)
    {
        var current = await storage.GetRecurringJobAsync(name, cancellationToken)
            ?? throw new InvalidOperationException($"No recurring job is named '{name}'.");
        CronSchedule.Parse(cron ?? current.Cron, timeZone ?? current.TimeZone);
        await UpdateRecurringAsync(
            new RecurringJobUpdate { Name = name, Cron = cron, TimeZone = timeZone, Now = timeProvider.GetUtcNow(), UpdatedBy = actor.Name },
            cancellationToken);
        await AuditAsync("update-schedule", name, new JsonObject { ["cron"] = cron, ["timeZone"] = timeZone }, cancellationToken);
    }

    public async Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string name, int count = 5, CancellationToken cancellationToken = default)
    {
        var recurring = await storage.GetRecurringJobAsync(name, cancellationToken)
            ?? throw new InvalidOperationException($"No recurring job is named '{name}'.");
        var from = recurring.LastOccurrence ?? recurring.CreatedAt;
        if (recurring.IsPaused && from < timeProvider.GetUtcNow())
        {
            from = timeProvider.GetUtcNow();
        }

        return CronSchedule.Parse(recurring.Cron, recurring.TimeZone).NextOccurrences(from, count);
    }

    public Task<JobDiagnosis> DiagnoseAsync(string jobName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);
        return JobDiagnoser.DiagnoseAsync(storage, Registry, timeProvider.GetUtcNow(), jobName, null, cancellationToken);
    }

    public async Task<JobDiagnosis> DiagnoseAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        var job = await storage.GetJobAsync(jobId, cancellationToken) ?? throw new InvalidOperationException($"No execution has the id {jobId}.");
        return await JobDiagnoser.DiagnoseAsync(storage, Registry, timeProvider.GetUtcNow(), job.JobName, job, cancellationToken);
    }

    public async Task<BackfillResult> BackfillAsync(string name, DateTimeOffset first, DateTimeOffset last, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        var recurring = await storage.GetRecurringJobAsync(name, cancellationToken)
            ?? throw new InvalidOperationException($"No recurring job is named '{name}'.");
        var definition = Find(name);
        var now = timeProvider.GetUtcNow();
        if (last > now || first > last)
        {
            throw new CronlynException(
                CronlynErrorCodes.BackfillRange,
                $"Cannot backfill '{name}' from {first:O} to {last:O}: the range must end at or before now ({now:O}) and start at or before its end.",
                "Pass a range in the past, its first occurrence before its last.");
        }

        var occurrences = CronSchedule.Parse(recurring.Cron, recurring.TimeZone).Between(first.AddTicks(-1), last, MaxBackfill + 1);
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

        var created = 0;
        foreach (var occurrence in occurrences)
        {
            if ((await storage.EnqueueAsync(CreateOccurrence(definition, recurring, occurrence, options, timeProvider), cancellationToken)).Created)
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

    public async Task PauseQueueAsync(string queue, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        await QueuePauses.SetAsync(storage, queue, paused: true, cancellationToken);
        await AuditAsync("pause-queue", queue, null, cancellationToken);
    }

    public async Task ResumeQueueAsync(string queue, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        await QueuePauses.SetAsync(storage, queue, paused: false, cancellationToken);
        await AuditAsync("resume-queue", queue, null, cancellationToken);
        engine.Wake();
    }

    public async Task<IReadOnlyList<QueueStatus>> GetQueuesAsync(CancellationToken cancellationToken = default)
    {
        var queues = new List<QueueStatus>();
        foreach (var queue in QueuePauses.Known(options, Registry))
        {
            queues.Add(new QueueStatus(queue, await QueuePauses.IsPausedAsync(storage, queue, cancellationToken)));
        }

        return queues;
    }

    public async Task CancelAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        var result = await storage.RequestCancellationAsync(jobId, timeProvider.GetUtcNow(), cancellationToken);
        if (result == CancelResult.Requested)
        {
            engine.CancelLocal(jobId);
        }

        await AuditAsync("cancel", jobId.ToString(), null, cancellationToken, result.ToString(), result is CancelResult.Cancelled or CancelResult.Requested);
    }

    public async Task RetryAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        var replayed = await storage.ReplayAsync(jobId, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync("retry", jobId.ToString(), null, cancellationToken, replayed ? "replayed" : "not dead-lettered", replayed);
        if (!replayed)
        {
            throw new InvalidOperationException($"Job {jobId} is not dead-lettered; only dead-lettered jobs can be replayed.");
        }

        engine.Wake();
    }

    public async Task<bool> DeleteAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        var deleted = await storage.DeleteJobAsync(jobId, cancellationToken);
        engine.CancelLocal(jobId);
        await AuditAsync("delete", jobId.ToString(), null, cancellationToken, deleted ? "deleted" : "not found", deleted);
        return deleted;
    }

    public Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken = default) => storage.GetJobAsync(jobId, cancellationToken);

    public async Task<IReadOnlyList<JobExecution>> GetExecutionsAsync(string jobName, CancellationToken cancellationToken = default)
    {
        var all = new List<JobExecution>();
        string? cursor = null;
        do
        {
            var page = await storage.QueryJobsAsync(new JobQuery { JobName = jobName, OldestFirst = true, Cursor = cursor, Limit = 500 }, cancellationToken);
            all.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return all;
    }

    public Task WaitUntilIdleAsync(CancellationToken cancellationToken = default) => engine.WaitUntilIdleAsync(null, cancellationToken);

    public JobChain Chain() => new(EnqueueChainAsync);

    private async Task<JobId> EnqueueChainAsync(JobChain chain, CancellationToken cancellationToken)
    {
        if (chain.Steps.Count == 0)
        {
            throw new InvalidOperationException("A chain needs at least one step: call Then<TJob>(payload).");
        }

        var definitions = chain.Steps.Select(s => Registry.Find(s.JobType)
            ?? throw new InvalidOperationException($"{s.JobType.Name} is not registered. Call cronlyn.Add{s.JobType.Name}Job().")).ToList();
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

        var id = (await storage.EnqueueAsync(job with { Metadata = metadata }, cancellationToken)).Id;
        engine.Wake();
        return id;
    }

    /// <summary>Builds a job to insert from its definition: queue, time-to-live, roles, payload version, concurrency key, idempotency window and the current trace.</summary>
    internal static NewJob CreateJob(JobDefinition definition, string? payload, EnqueueOptions? enqueue, CronlynBuilder cronlyn, TimeProvider timeProvider, DateTimeOffset? runAt = null)
    {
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
            Debounce = enqueue is { IdempotencyKey: not null, Debounce: true },
            ConcurrencyKey = definition.Options.ConcurrencyKeySelector is { } selector
                ? selector(payload is null || definition.PayloadTypeInfo is null ? null : JsonSerializer.Deserialize(payload, definition.PayloadTypeInfo))
                : null,
            RequiredRoles = [.. definition.Options.RequiredRoles],
            Metadata = metadata,
        };
    }

    /// <summary>Stores several jobs atomically (all or none) through <see cref="IJobStorage.EnqueueBatchAsync"/>; returns their ids, in order.</summary>
    internal async Task<IReadOnlyList<JobId>> EnqueueBatchAsync(
        IReadOnlyList<(JobDefinition Definition, string? Payload, EnqueueOptions? Options)> jobs, CancellationToken cancellationToken)
    {
        var results = await storage.EnqueueBatchAsync([.. jobs.Select(j => CreateJob(j.Definition, j.Payload, j.Options, options, timeProvider))], cancellationToken);
        engine.Wake();
        return [.. results.Select(r => r.Id)];
    }

    private async Task<JobId> StoreAsync(JobDefinition definition, string? payload, EnqueueOptions? enqueue, DateTimeOffset? runAt, CancellationToken cancellationToken)
    {
        var result = await storage.EnqueueAsync(CreateJob(definition, payload, enqueue, options, timeProvider, runAt), cancellationToken);
        engine.Wake();
        return result.Id;
    }

    private async Task UpdateRecurringAsync(RecurringJobUpdate update, CancellationToken cancellationToken)
    {
        if (!await storage.UpdateRecurringJobAsync(update, cancellationToken))
        {
            throw new InvalidOperationException($"No recurring job is named '{update.Name}'.");
        }
    }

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

    public async Task<int> RetryManyAsync(RetryFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var query = ToQuery(filter);
        var replayed = 0;
        string? cursor = null;
        do
        {
            // One page at a time: the cursor is keyset (creation time, id), so replaying the jobs of a page never shifts the next one.
            var page = await storage.QueryJobsAsync(query with { Cursor = cursor, Limit = 500 }, cancellationToken);
            foreach (var job in page.Items)
            {
                if (await storage.ReplayAsync(job.Id, timeProvider.GetUtcNow(), cancellationToken))
                {
                    replayed++;
                    await AuditAsync("retry", job.Id.ToString(), null, cancellationToken, "replayed");
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        if (replayed > 0)
        {
            engine.Wake();
        }

        return replayed;
    }

    internal static JobQuery ToQuery(RetryFilter filter) => new()
    {
        JobName = filter.JobName,
        Queue = filter.Queue,
        States = [JobState.DeadLettered],
        CreatedAtOrAfter = filter.CreatedAtOrAfter,
        CreatedBefore = filter.CreatedBefore,
        OldestFirst = true,
    };

    /// <summary>One occurrence of a recurring job, keyed by its occurrence (created once, by a node or a backfill); on a date the job skips, created Skipped with the reason.</summary>
    internal static NewJob CreateOccurrence(JobDefinition definition, RecurringJob recurring, DateTimeOffset occurrence, CronlynBuilder cronlyn, TimeProvider timeProvider)
    {
        var job = CreateJob(definition, recurring.Payload, null, cronlyn, timeProvider) with
        {
            OccurrenceKey = $"{recurring.Name}@{occurrence.UtcDateTime:O}",
            RecurringJobName = recurring.Name,
        };
        return Holidays.ReasonFor(cronlyn, definition, occurrence, recurring.TimeZone) is { } reason
            ? job with { State = JobState.Skipped, Metadata = new Dictionary<string, string>(job.Metadata, StringComparer.Ordinal) { [Holidays.SkipReasonKey] = reason } }
            : job;
    }
}
