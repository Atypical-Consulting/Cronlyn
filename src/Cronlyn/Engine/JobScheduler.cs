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
    IServiceProvider services) : IJobScheduler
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

    public async Task PauseRecurringAsync(string name, string? reason = null, CancellationToken cancellationToken = default)
    {
        CheckPauseReason(reason);
        await UpdateRecurringAsync(
            new RecurringJobUpdate { Name = name, IsPaused = true, PauseReason = reason, Now = timeProvider.GetUtcNow(), UpdatedBy = actor.Name },
            cancellationToken);
        await AuditAsync("pause", name, reason is null ? null : new JsonObject { ["reason"] = reason }, cancellationToken);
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
        var job = await EnqueueFilters.ApplyAsync(services, CreateJob(Find(name), recurring.Payload, null, options, timeProvider) with { RecurringJobName = name }, cancellationToken);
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

    public async Task<JobDiagnosis?> DiagnoseAsync(JobId jobId, CancellationToken cancellationToken = default)
        => await storage.GetJobAsync(jobId, cancellationToken) is { } job
            ? await JobDiagnoser.DiagnoseAsync(storage, Registry, timeProvider.GetUtcNow(), job.JobName, job, cancellationToken)
            : null;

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
            var job = await EnqueueFilters.ApplyToOccurrenceAsync(services, CreateOccurrence(definition, recurring, occurrence, options, timeProvider), cancellationToken);
            if ((await storage.EnqueueAsync(job, cancellationToken)).Created)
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
            var left = deadline - timeProvider.GetUtcNow();
            if (job is null || IsFinished(job.State) || left <= TimeSpan.Zero)
            {
                return job;
            }

            // A job run by this node wakes the wait as soon as its attempt ends; one run by another node is seen at the next read.
            using var delay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var poll = Task.Delay(left < PollInterval ? left : PollInterval, timeProvider, delay.Token);
            await Task.WhenAny(attemptEnded, poll);
            await delay.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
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
            Tags = JobTags.Validate(definition.Name, enqueue?.Tags) ?? NewJob.Empty,
            Metadata = metadata,
        };
    }

    /// <summary>Stores several jobs atomically (all or none) through <see cref="IJobStorage.EnqueueBatchAsync"/>; returns their ids, in order.</summary>
    internal async Task<IReadOnlyList<JobId>> EnqueueBatchAsync(
        IReadOnlyList<(JobDefinition Definition, string? Payload, EnqueueOptions? Options)> jobs, CancellationToken cancellationToken)
    {
        var created = new List<NewJob>(jobs.Count);
        foreach (var (definition, payload, enqueue) in jobs)
        {
            created.Add(await EnqueueFilters.ApplyAsync(services, CreateJob(definition, payload, enqueue, options, timeProvider), cancellationToken));
        }

        var results = await storage.EnqueueBatchAsync(created, cancellationToken);
        engine.Wake();
        return [.. results.Select(r => r.Id)];
    }

    private async Task<JobId> StoreAsync(JobDefinition definition, string? payload, EnqueueOptions? enqueue, DateTimeOffset? runAt, CancellationToken cancellationToken)
    {
        var job = await EnqueueFilters.ApplyAsync(services, CreateJob(definition, payload, enqueue, options, timeProvider, runAt), cancellationToken);
        var result = await storage.EnqueueAsync(job, cancellationToken);
        engine.Wake();
        return result.Id;
    }

    // A job cancelled before it started: the caller raises the event (a running job's is raised by the node that ran it).
    private async Task RaiseCancelledAsync(JobId jobId, CancellationToken cancellationToken)
    {
        if (engine.Events.HasHandlers && await storage.GetJobAsync(jobId, cancellationToken) is { } job)
        {
            engine.Events.Raise(JobEvents.From(job, JobEventKind.Cancelled, job.FinishedAt ?? timeProvider.GetUtcNow(), 0));
        }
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
