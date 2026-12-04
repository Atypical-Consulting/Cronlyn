using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Cronlyn.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Cronlyn.EntityFrameworkCore;

/// <summary>
/// The EF Core provider. It never calls <c>SaveChanges</c> and never tracks entities: reads are no-tracking queries, writes are
/// <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> and parameterized INSERTs, all on the DbContext's connection and inside its current
/// transaction when there is one (otherwise in a read-committed transaction of their own).
/// </summary>
/// <remarks>
/// Concurrency across nodes: every state change is a conditional UPDATE (the row is claimed, completed or released only if it is still in the
/// expected state, node and attempt), unique keys make occurrence and idempotency keys insert-once (a failed insert rolls back to a savepoint,
/// which keeps a caller's transaction usable), and acquisitions that check concurrency limits are serialized by an UPDATE on one lock row.
/// </remarks>
internal sealed class EntityFrameworkCoreJobStorage<TContext>(TContext db) : IJobStorage
    where TContext : DbContext
{
    private const int PageSize = 100;
    private const string Savepoint = "cronlyn";

    internal TContext Db { get; } = db;

    private IQueryable<JobRow> Jobs => Db.Set<JobRow>().AsNoTracking();

    public async Task PingAsync(CancellationToken cancellationToken)
        => await Db.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken);

    // ---------------------------------------------------------------- jobs

    public Task<EnqueueResult> EnqueueAsync(NewJob job, CancellationToken cancellationToken)
        => InTransactionAsync(() => EnqueueCoreAsync(job, cancellationToken), cancellationToken);

    private async Task<EnqueueResult> EnqueueCoreAsync(NewJob job, CancellationToken cancellationToken)
    {
        if (job.OccurrenceKey is { } occurrence && await FindByOccurrenceAsync(occurrence, cancellationToken) is { } existingOccurrence)
        {
            return new EnqueueResult(existingOccurrence, false);
        }

        var id = Key(job.Id);
        if (job.IdempotencyKey is { } key && await ClaimIdempotencyKeyAsync(job, id, key, cancellationToken) is { } existingKey)
        {
            return new EnqueueResult(existingKey, false);
        }

        var state = job.State;
        if (state != JobState.Skipped && job.SkipIfRecurringJobRunning && job.RecurringJobName is { } recurring
            && await Jobs.AnyAsync(j => j.RecurringJobName == recurring && j.State == JobState.Running, cancellationToken))
        {
            state = JobState.Skipped;
        }

        var row = new JobRow
        {
            Id = id,
            JobName = job.JobName,
            State = state,
            Queue = job.Queue,
            Payload = job.Payload,
            PayloadVersion = job.PayloadVersion,
            CreatedAt = Ticks(job.CreatedAt),
            DueAt = Ticks(job.DueAt),
            ExpiresAt = Ticks(job.ExpiresAt),
            FinishedAt = state == JobState.Skipped ? Ticks(job.CreatedAt) : null,
            IdempotencyKey = job.IdempotencyKey,
            OccurrenceKey = job.OccurrenceKey,
            RecurringJobName = job.RecurringJobName,
            ConcurrencyKey = job.ConcurrencyKey,
            RequiredRoles = JsonSerializer.Serialize(job.RequiredRoles),
            Metadata = JsonSerializer.Serialize(job.Metadata),
        };

        if (job.OccurrenceKey is null)
        {
            await InsertAsync(row, cancellationToken);
        }
        else if (!await TryInsertAsync(row, cancellationToken))
        {
            // Another node inserted the same occurrence first.
            return new EnqueueResult(await FindByOccurrenceAsync(job.OccurrenceKey, cancellationToken)
                ?? throw new InvalidOperationException($"Could not insert the job for occurrence '{job.OccurrenceKey}'."), false);
        }

        return new EnqueueResult(job.Id, true);
    }

    private async Task<JobId?> FindByOccurrenceAsync(string occurrenceKey, CancellationToken cancellationToken)
        => await Jobs.Where(j => j.OccurrenceKey == occurrenceKey).Select(j => j.Id).FirstOrDefaultAsync(cancellationToken) is { } id ? Parse(id) : null;

    /// <summary>Takes the idempotency key for <paramref name="id"/>, or returns the job that holds it within the window.</summary>
    private async Task<JobId?> ClaimIdempotencyKeyAsync(NewJob job, string id, string key, CancellationToken cancellationToken)
    {
        var name = job.JobName;
        var created = Ticks(job.CreatedAt);
        var windowStart = job.IdempotencyWindowStart is { } start ? Ticks(start) : long.MinValue;
        var keys = Db.Set<IdempotencyRow>();
        for (var i = 0; i < 5; i++)
        {
            var holder = await keys.AsNoTracking().Where(k => k.JobName == name && k.Key == key).FirstOrDefaultAsync(cancellationToken);
            if (holder is null)
            {
                if (await TryInsertAsync(new IdempotencyRow { JobName = name, Key = key, JobId = id, CreatedAt = created }, cancellationToken))
                {
                    return null;
                }

                continue;
            }

            if (holder.CreatedAt >= windowStart)
            {
                return Parse(holder.JobId);
            }

            // The holder is older than the window: take the key over, unless another enqueue just did.
            var taken = await keys.Where(k => k.JobName == name && k.Key == key && k.JobId == holder.JobId)
                .ExecuteUpdateAsync(s => s.SetProperty(k => k.JobId, id).SetProperty(k => k.CreatedAt, created), cancellationToken);
            if (taken == 1)
            {
                return null;
            }
        }

        // ponytail: a MySQL caller transaction at REPEATABLE READ may not see a key committed after its snapshot; it ends up here.
        throw new InvalidOperationException($"Could not claim the idempotency key '{key}' of '{name}' under contention.");
    }

    public async Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        var row = await Jobs.FirstOrDefaultAsync(j => j.Id == id, cancellationToken);
        return row is null ? null : ToModel(row);
    }

    public async Task<IReadOnlyList<JobExecution>> GetJobsAsync(IReadOnlyCollection<JobId> jobIds, CancellationToken cancellationToken)
    {
        var ids = jobIds.Select(Key).Distinct().ToList();
        var rows = ids.Count == 0 ? [] : await Jobs.Where(j => ids.Contains(j.Id)).ToListAsync(cancellationToken);
        return [.. rows.Select(ToModel)];
    }

    public async Task<IReadOnlyList<JobAttempt>> GetAttemptsAsync(JobId jobId, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        var rows = await Db.Set<AttemptRow>().AsNoTracking().Where(a => a.JobId == id).OrderBy(a => a.Number).ToListAsync(cancellationToken);
        return [.. rows.Select(ToModel)];
    }

    public async Task<Page<JobExecution>> QueryJobsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        var q = Filter(query);
        if (query.Cursor is { } cursor)
        {
            var (t, id) = ParseCursor(cursor);
            q = query.OldestFirst
                ? q.Where(j => j.CreatedAt > t || (j.CreatedAt == t && string.Compare(j.Id, id) > 0))
                : q.Where(j => j.CreatedAt < t || (j.CreatedAt == t && string.Compare(j.Id, id) < 0));
        }

        q = query.OldestFirst ? q.OrderBy(j => j.CreatedAt).ThenBy(j => j.Id) : q.OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id);
        var limit = Math.Max(1, query.Limit);
        var rows = await q.Take(limit + 1).ToListAsync(cancellationToken);
        var next = rows.Count > limit ? Cursor(rows[limit - 1].CreatedAt, rows[limit - 1].Id) : null;
        return new Page<JobExecution>([.. rows.Take(limit).Select(ToModel)], next);
    }

    public Task<long> CountJobsAsync(JobQuery query, CancellationToken cancellationToken)
        => Filter(query).LongCountAsync(cancellationToken);

    private IQueryable<JobRow> Filter(JobQuery query)
    {
        var q = Jobs;
        if (query.JobName is { } name)
        {
            q = q.Where(j => j.JobName == name);
        }

        if (query.States is { } states)
        {
            var list = states.ToList();
            q = q.Where(j => list.Contains(j.State));
        }

        if (query.Queue is { } queue)
        {
            q = q.Where(j => j.Queue == queue);
        }

        if (query.RecurringJobName is { } recurring)
        {
            q = q.Where(j => j.RecurringJobName == recurring);
        }

        if (query.DueAtOrBefore is { } due)
        {
            var t = Ticks(due);
            q = q.Where(j => j.DueAt <= t);
        }

        if (query.CreatedAtOrAfter is { } from)
        {
            var t = Ticks(from);
            q = q.Where(j => j.CreatedAt >= t);
        }

        if (query.CreatedBefore is { } before)
        {
            var t = Ticks(before);
            q = q.Where(j => j.CreatedAt < t);
        }

        return q;
    }

    public Task<bool> DeleteJobAsync(JobId jobId, CancellationToken cancellationToken)
        => InTransactionAsync(async () => await DeleteJobsAsync([Key(jobId)], cancellationToken) > 0, cancellationToken);

    /// <summary>Deletes jobs with their attempts, logs, stored values and idempotency keys. Call inside a transaction.</summary>
    private async Task<int> DeleteJobsAsync(List<string> ids, CancellationToken cancellationToken)
    {
        var scopes = ids.Select(id => $"job:{id}").ToList();
        await Db.Set<AttemptRow>().Where(a => ids.Contains(a.JobId)).ExecuteDeleteAsync(cancellationToken);
        await Db.Set<LogRow>().Where(l => ids.Contains(l.JobId)).ExecuteDeleteAsync(cancellationToken);
        await Db.Set<ValueRow>().Where(v => scopes.Contains(v.Scope)).ExecuteDeleteAsync(cancellationToken);
        await Db.Set<IdempotencyRow>().Where(k => ids.Contains(k.JobId)).ExecuteDeleteAsync(cancellationToken);
        return await Db.Set<JobRow>().Where(j => ids.Contains(j.Id)).ExecuteDeleteAsync(cancellationToken);
    }

    public Task<int> PromoteDueJobsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var t = Ticks(now);
        return Db.Set<JobRow>().Where(j => j.State == JobState.Scheduled && j.DueAt <= t)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Enqueued), cancellationToken);
    }

    public async Task<IReadOnlyList<JobId>> ExpireJobsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var t = Ticks(now);
        var candidates = await Jobs.Where(j => (j.State == JobState.Scheduled || j.State == JobState.Enqueued) && j.ExpiresAt <= t)
            .Select(j => j.Id).ToListAsync(cancellationToken);
        var expired = new List<JobId>();
        foreach (var id in candidates)
        {
            // One conditional UPDATE per job: a job claimed in between is no longer Scheduled or Enqueued and stays claimed.
            var updated = await Db.Set<JobRow>().Where(j => j.Id == id && (j.State == JobState.Scheduled || j.State == JobState.Enqueued) && j.ExpiresAt <= t)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Expired).SetProperty(j => j.FinishedAt, t), cancellationToken);
            if (updated == 1)
            {
                expired.Add(Parse(id));
            }
        }

        return expired;
    }

    // ---------------------------------------------------------------- leasing

    public Task<JobLease?> TryAcquireAsync(AcquireRequest request, CancellationToken cancellationToken) => InTransactionAsync(async () =>
    {
        var now = Ticks(request.Now);
        var names = request.JobNames.ToList();
        var limits = request.Limits.Where(l => names.Contains(l.Key)).ToDictionary(l => l.Key, l => l.Value);
        var running = new Dictionary<(string Name, string? Key), int>();
        if (limits.Count > 0)
        {
            // ponytail: one lock row serializes every acquisition that checks limits (the counts must not change until the claim commits).
            // Per-job-name lock rows if acquisitions under limits become the bottleneck.
            await Db.Set<LockRow>().Where(l => l.Name == CronlynModelBuilderExtensions.AcquireLock)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.Version, l => l.Version + 1), cancellationToken);
            var limited = limits.Keys.ToList();
            var counts = await Jobs.Where(j => j.State == JobState.Running && limited.Contains(j.JobName))
                .GroupBy(j => new { j.JobName, j.ConcurrencyKey })
                .Select(g => new { g.Key.JobName, g.Key.ConcurrencyKey, Count = g.Count() })
                .ToListAsync(cancellationToken);
            foreach (var count in counts)
            {
                running[(count.JobName, count.ConcurrencyKey)] = count.Count;
            }
        }

        var saturated = limits.Where(l => l.Value.MaxConcurrency is { } max && running.Where(r => r.Key.Name == l.Key).Sum(r => r.Value) >= max).Select(l => l.Key);
        var eligible = names.Except(saturated).ToList();
        if (eligible.Count == 0)
        {
            return null;
        }

        bool Allowed(JobRow job)
            => JsonSerializer.Deserialize<string[]>(job.RequiredRoles)!.All(request.Roles.Contains)
               && !(job.ConcurrencyKey is { } key && limits.TryGetValue(job.JobName, out var limit) && limit.MaxPerKey is { } maxPerKey
                    && running.GetValueOrDefault((job.JobName, key)) >= maxPerKey);

        foreach (var queue in request.Queues)
        {
            long afterDue = long.MinValue;
            string? afterId = null;
            while (true)
            {
                var q = Jobs.Where(j => j.Queue == queue && eligible.Contains(j.JobName)
                    && (j.State == JobState.Enqueued || (j.State == JobState.Scheduled && j.DueAt <= now))
                    && (j.ExpiresAt == null || j.ExpiresAt > now));
                if (afterId is not null)
                {
                    q = q.Where(j => j.DueAt > afterDue || (j.DueAt == afterDue && string.Compare(j.Id, afterId) > 0));
                }

                var page = await q.OrderBy(j => j.DueAt).ThenBy(j => j.Id).Take(PageSize).ToListAsync(cancellationToken);
                foreach (var job in page.Where(Allowed))
                {
                    if (await ClaimAsync(job, request.NodeId, now, cancellationToken) is { } lease)
                    {
                        return lease;
                    }
                }

                if (page.Count < PageSize)
                {
                    break;
                }

                (afterDue, afterId) = (page[^1].DueAt, page[^1].Id);
            }
        }

        return null;
    }, cancellationToken);

    private async Task<JobLease?> ClaimAsync(JobRow job, string nodeId, long now, CancellationToken cancellationToken)
    {
        var attempt = job.Attempt + 1;
        var claimed = await Db.Set<JobRow>()
            .Where(j => j.Id == job.Id && j.Attempt == job.Attempt
                && (j.State == JobState.Enqueued || (j.State == JobState.Scheduled && j.DueAt <= now))
                && (j.ExpiresAt == null || j.ExpiresAt > now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Running)
                .SetProperty(j => j.NodeId, nodeId)
                .SetProperty(j => j.StartedAt, now)
                .SetProperty(j => j.FinishedAt, (long?)null)
                .SetProperty(j => j.Attempt, attempt), cancellationToken);
        if (claimed == 0)
        {
            return null; // another node claimed it (or cancelled/expired it) since the read
        }

        await InsertAsync(new AttemptRow { JobId = job.Id, Number = attempt, NodeId = nodeId, StartedAt = now }, cancellationToken);
        var row = await Jobs.FirstAsync(j => j.Id == job.Id, cancellationToken);
        return new JobLease(ToModel(row), nodeId, attempt);
    }

    public Task<bool> CompleteAttemptAsync(JobLease lease, AttemptCompletion completion, CancellationToken cancellationToken) => InTransactionAsync(async () =>
    {
        var id = Key(lease.Job.Id);
        var finished = Ticks(completion.FinishedAt);
        long? finishedAt = IsFinal(completion.NewState) ? finished : null;
        var updated = await Db.Set<JobRow>()
            .Where(j => j.Id == id && j.State == JobState.Running && j.NodeId == lease.NodeId && j.Attempt == lease.Attempt)
            .ExecuteUpdateAsync(s =>
            {
                s.SetProperty(j => j.State, completion.NewState);
                s.SetProperty(j => j.FinishedAt, finishedAt);
                s.SetProperty(j => j.Result, completion.Result);
                s.SetProperty(j => j.ErrorCode, completion.ErrorCode);
                if (completion.NextDueAt is { } due)
                {
                    s.SetProperty(j => j.DueAt, Ticks(due));
                }
            }, cancellationToken);
        if (updated == 0)
        {
            return false; // fenced: the job was released, deleted or completed elsewhere
        }

        var attempts = Db.Set<AttemptRow>().Where(a => a.JobId == id && a.Number == lease.Attempt);
        string? metadata = null;
        if (completion.AttemptMetadata is { Count: > 0 } extra)
        {
            var current = JsonSerializer.Deserialize<Dictionary<string, string>>(await attempts.AsNoTracking().Select(a => a.Metadata).FirstOrDefaultAsync(cancellationToken) ?? "{}")!;
            foreach (var (k, v) in extra)
            {
                current[k] = v;
            }

            metadata = JsonSerializer.Serialize(current);
        }

        await attempts.ExecuteUpdateAsync(s =>
        {
            s.SetProperty(a => a.FinishedAt, finished);
            s.SetProperty(a => a.Outcome, completion.Outcome);
            s.SetProperty(a => a.CountsTowardRetries, completion.CountsTowardRetries);
            s.SetProperty(a => a.ExceptionType, completion.ExceptionType);
            s.SetProperty(a => a.ExceptionMessage, completion.ExceptionMessage);
            s.SetProperty(a => a.ExceptionDetails, completion.ExceptionDetails);
            s.SetProperty(a => a.ErrorCode, completion.ErrorCode);
            if (metadata is not null)
            {
                s.SetProperty(a => a.Metadata, metadata);
            }
        }, cancellationToken);

        foreach (var followUp in completion.FollowUpJobs)
        {
            await EnqueueCoreAsync(followUp, cancellationToken);
        }

        return true;
    }, cancellationToken);

    public async Task<CancelResult> RequestCancellationAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        var t = Ticks(now);
        var jobs = Db.Set<JobRow>().Where(j => j.Id == id);
        while (true)
        {
            // Each branch is one conditional UPDATE; when the state moved in between, read it again.
            switch (await jobs.AsNoTracking().Select(j => (JobState?)j.State).FirstOrDefaultAsync(cancellationToken))
            {
                case null:
                    return CancelResult.NotFound;
                case JobState.Scheduled or JobState.Enqueued:
                    if (await jobs.Where(j => j.State == JobState.Scheduled || j.State == JobState.Enqueued)
                            .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Cancelled).SetProperty(j => j.FinishedAt, t), cancellationToken) == 1)
                    {
                        return CancelResult.Cancelled;
                    }

                    break;
                case JobState.Running:
                    if (await jobs.Where(j => j.State == JobState.Running)
                            .ExecuteUpdateAsync(s => s.SetProperty(j => j.CancelRequested, true), cancellationToken) == 1)
                    {
                        return CancelResult.Requested;
                    }

                    break;
                default:
                    return CancelResult.AlreadyFinished;
            }
        }
    }

    public async Task<bool> ReplayAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        var t = Ticks(now);
        return await Db.Set<JobRow>().Where(j => j.Id == id && j.State == JobState.DeadLettered)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Enqueued)
                .SetProperty(j => j.DueAt, t)
                .SetProperty(j => j.RetryBudgetStart, j => j.Attempt)
                .SetProperty(j => j.ErrorCode, (string?)null)
                .SetProperty(j => j.FinishedAt, (long?)null)
                .SetProperty(j => j.CancelRequested, false), cancellationToken) == 1;
    }

    // ---------------------------------------------------------------- nodes

    public async Task<IReadOnlyList<JobId>> HeartbeatAsync(NodeInfo node, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var t = Ticks(now);
        var roles = JsonSerializer.Serialize(node.Roles);
        long? startedAt = node.StartedAt == default ? null : Ticks(node.StartedAt);
        var nodeId = node.NodeId;
        Task<int> UpdateAsync() => Db.Set<NodeRow>().Where(n => n.NodeId == nodeId).ExecuteUpdateAsync(s =>
        {
            s.SetProperty(n => n.Status, NodeStatus.Active);
            s.SetProperty(n => n.LastHeartbeatAt, t);
            s.SetProperty(n => n.Roles, roles);
            if (startedAt is { } started)
            {
                s.SetProperty(n => n.StartedAt, started);
            }
        }, cancellationToken);

        if (await UpdateAsync() == 0)
        {
            await InTransactionAsync(async () =>
            {
                var row = new NodeRow { NodeId = nodeId, Roles = roles, Status = NodeStatus.Active, StartedAt = startedAt ?? t, LastHeartbeatAt = t };
                return await TryInsertAsync(row, cancellationToken) || await UpdateAsync() == 1;
            }, cancellationToken);
        }

        var ids = await Jobs.Where(j => j.State == JobState.Running && j.NodeId == nodeId && j.CancelRequested).Select(j => j.Id).ToListAsync(cancellationToken);
        return [.. ids.Select(Parse)];
    }

    public Task<IReadOnlyList<JobId>> MarkDeadNodesAsync(DateTimeOffset silentSince, DateTimeOffset now, CancellationToken cancellationToken) => InTransactionAsync<IReadOnlyList<JobId>>(async () =>
    {
        var silent = Ticks(silentSince);
        var t = Ticks(now);
        var released = new List<JobId>();
        var candidates = await Db.Set<NodeRow>().AsNoTracking().Where(n => n.Status == NodeStatus.Active && n.LastHeartbeatAt < silent)
            .Select(n => n.NodeId).ToListAsync(cancellationToken);
        foreach (var nodeId in candidates)
        {
            // The conditional UPDATE locks the node row: a concurrent caller waits, then finds it Dead and releases nothing.
            if (await Db.Set<NodeRow>().Where(n => n.NodeId == nodeId && n.Status == NodeStatus.Active && n.LastHeartbeatAt < silent)
                    .ExecuteUpdateAsync(s => s.SetProperty(n => n.Status, NodeStatus.Dead), cancellationToken) == 0)
            {
                continue;
            }

            var running = await Jobs.Where(j => j.State == JobState.Running && j.NodeId == nodeId).Select(j => new { j.Id, j.Attempt }).ToListAsync(cancellationToken);
            foreach (var job in running)
            {
                if (await Db.Set<JobRow>().Where(j => j.Id == job.Id && j.State == JobState.Running && j.NodeId == nodeId && j.Attempt == job.Attempt)
                        .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Enqueued).SetProperty(j => j.DueAt, t), cancellationToken) == 0)
                {
                    continue;
                }

                await Db.Set<AttemptRow>().Where(a => a.JobId == job.Id && a.Number == job.Attempt)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(a => a.FinishedAt, t)
                        .SetProperty(a => a.Outcome, AttemptOutcome.Released)
                        .SetProperty(a => a.CountsTowardRetries, false), cancellationToken);
                released.Add(Parse(job.Id));
            }
        }

        return released;
    }, cancellationToken);

    public async Task StopNodeAsync(string nodeId, DateTimeOffset now, CancellationToken cancellationToken)
        => await Db.Set<NodeRow>().Where(n => n.NodeId == nodeId).ExecuteUpdateAsync(s => s.SetProperty(n => n.Status, NodeStatus.Stopped), cancellationToken);

    public async Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken)
    {
        var rows = await Db.Set<NodeRow>().AsNoTracking().OrderBy(n => n.NodeId).ToListAsync(cancellationToken);
        return [.. rows.Select(n => new NodeInfo
        {
            NodeId = n.NodeId,
            Roles = JsonSerializer.Deserialize<string[]>(n.Roles)!,
            Status = n.Status,
            StartedAt = Time(n.StartedAt),
            LastHeartbeatAt = Time(n.LastHeartbeatAt),
        })];
    }

    // ---------------------------------------------------------------- recurring jobs

    public Task<RecurringJob> SeedRecurringJobAsync(RecurringJobSeed seed, CancellationToken cancellationToken) => InTransactionAsync(async () =>
    {
        var t = Ticks(seed.Now);
        var name = seed.Name;
        var set = Db.Set<RecurringJobRow>();
        while (true)
        {
            var existing = await set.AsNoTracking().FirstOrDefaultAsync(r => r.Name == name, cancellationToken);
            if (existing is null)
            {
                var row = new RecurringJobRow
                {
                    Name = name, Cron = seed.Cron, TimeZone = seed.TimeZone, Payload = seed.Payload,
                    CodeCron = seed.Cron, CodeTimeZone = seed.TimeZone, CreatedAt = t, UpdatedAt = t,
                };
                if (await TryInsertAsync(row, cancellationToken))
                {
                    return ToModel(row);
                }

                continue; // another node seeded it first
            }

            if (existing.CodeCron != seed.Cron || existing.CodeTimeZone != seed.TimeZone)
            {
                // The schedule in code changed: the code wins over a runtime change.
                await set.Where(r => r.Name == name).ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Cron, seed.Cron)
                    .SetProperty(r => r.TimeZone, seed.TimeZone)
                    .SetProperty(r => r.CodeCron, seed.Cron)
                    .SetProperty(r => r.CodeTimeZone, seed.TimeZone)
                    .SetProperty(r => r.Payload, seed.Payload)
                    .SetProperty(r => r.UpdatedAt, t), cancellationToken);
            }
            else if (existing.Payload != seed.Payload)
            {
                await set.Where(r => r.Name == name).ExecuteUpdateAsync(s => s.SetProperty(r => r.Payload, seed.Payload), cancellationToken);
            }

            return ToModel(await set.AsNoTracking().FirstAsync(r => r.Name == name, cancellationToken));
        }
    }, cancellationToken);

    public async Task<RecurringJob?> GetRecurringJobAsync(string name, CancellationToken cancellationToken)
    {
        var row = await Db.Set<RecurringJobRow>().AsNoTracking().FirstOrDefaultAsync(r => r.Name == name, cancellationToken);
        return row is null ? null : ToModel(row);
    }

    public async Task<IReadOnlyList<RecurringJob>> GetRecurringJobsAsync(CancellationToken cancellationToken)
    {
        var rows = await Db.Set<RecurringJobRow>().AsNoTracking().OrderBy(r => r.Name).ToListAsync(cancellationToken);
        return [.. rows.Select(ToModel)];
    }

    public async Task<bool> UpdateRecurringJobAsync(RecurringJobUpdate update, CancellationToken cancellationToken)
    {
        var t = Ticks(update.Now);
        long? last = update.LastOccurrence is { } l ? Ticks(l) : null;
        return await Db.Set<RecurringJobRow>().Where(r => r.Name == update.Name).ExecuteUpdateAsync(s =>
        {
            if (update.Cron is not null)
            {
                s.SetProperty(r => r.Cron, update.Cron);
            }

            if (update.TimeZone is not null)
            {
                s.SetProperty(r => r.TimeZone, update.TimeZone);
            }

            if (update.IsPaused is { } paused)
            {
                s.SetProperty(r => r.IsPaused, paused);
            }

            if (last is not null)
            {
                s.SetProperty(r => r.LastOccurrence, last);
            }

            s.SetProperty(r => r.UpdatedAt, t);
            s.SetProperty(r => r.UpdatedBy, update.UpdatedBy);
        }, cancellationToken) == 1;
    }

    public async Task<bool> TryAdvanceRecurringJobAsync(string name, DateTimeOffset? expectedLastOccurrence, DateTimeOffset occurrence, CancellationToken cancellationToken)
    {
        long? next = Ticks(occurrence);
        var q = Db.Set<RecurringJobRow>().Where(r => r.Name == name);
        if (expectedLastOccurrence is { } expected)
        {
            var e = Ticks(expected);
            q = q.Where(r => r.LastOccurrence == e);
        }
        else
        {
            q = q.Where(r => r.LastOccurrence == null);
        }

        return await q.ExecuteUpdateAsync(s => s.SetProperty(r => r.LastOccurrence, next), cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<string>> RemoveRecurringJobsExceptAsync(IReadOnlyCollection<string> keep, CancellationToken cancellationToken)
    {
        var kept = keep.ToList();
        var removed = await Db.Set<RecurringJobRow>().AsNoTracking().Where(r => !kept.Contains(r.Name)).Select(r => r.Name).ToListAsync(cancellationToken);
        if (removed.Count > 0)
        {
            await Db.Set<RecurringJobRow>().Where(r => removed.Contains(r.Name)).ExecuteDeleteAsync(cancellationToken);
        }

        return removed;
    }

    // ---------------------------------------------------------------- logs, progress, audit

    public async Task AppendLogsAsync(IReadOnlyList<ExecutionLogEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await InTransactionAsync(async () =>
        {
            foreach (var e in entries)
            {
                await InsertAsync(new LogRow
                {
                    JobId = Key(e.JobId), Attempt = e.Attempt, Timestamp = Ticks(e.Timestamp), Level = e.Level,
                    Category = e.Category, Message = e.Message, Exception = e.Exception,
                }, cancellationToken);
            }

            return true;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<ExecutionLogEntry>> GetLogsAsync(JobId jobId, int? attempt, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        var q = Db.Set<LogRow>().AsNoTracking().Where(l => l.JobId == id);
        if (attempt is { } a)
        {
            q = q.Where(l => l.Attempt == a);
        }

        var rows = await q.OrderBy(l => l.Id).ToListAsync(cancellationToken);
        return [.. rows.Select(l => new ExecutionLogEntry
        {
            JobId = jobId, Attempt = l.Attempt, Timestamp = Time(l.Timestamp), Level = l.Level,
            Category = l.Category, Message = l.Message, Exception = l.Exception,
        })];
    }

    public async Task SetProgressAsync(JobId jobId, int percent, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        await Db.Set<JobRow>().Where(j => j.Id == id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Progress, percent), cancellationToken);
    }

    public Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken) => InsertAsync(new AuditRow
    {
        Id = entry.Id.ToString("N"), Timestamp = Ticks(entry.Timestamp), Actor = entry.Actor, Source = entry.Source, Action = entry.Action,
        Target = entry.Target, Arguments = entry.Arguments, Result = entry.Result, Succeeded = entry.Succeeded,
    }, cancellationToken);

    public async Task<Page<AuditEntry>> QueryAuditAsync(AuditQuery query, CancellationToken cancellationToken)
    {
        var q = Db.Set<AuditRow>().AsNoTracking();
        if (query.Target is { } target)
        {
            q = q.Where(a => a.Target == target);
        }

        if (query.Actor is { } actor)
        {
            q = q.Where(a => a.Actor == actor);
        }

        if (query.Source is { } source)
        {
            q = q.Where(a => a.Source == source);
        }

        if (query.Action is { } action)
        {
            q = q.Where(a => a.Action == action);
        }

        if (query.AtOrAfter is { } from)
        {
            var t = Ticks(from);
            q = q.Where(a => a.Timestamp >= t);
        }

        if (query.Before is { } before)
        {
            var t = Ticks(before);
            q = q.Where(a => a.Timestamp < t);
        }

        if (query.Cursor is { } cursor)
        {
            var (t, id) = ParseCursor(cursor);
            q = q.Where(a => a.Timestamp < t || (a.Timestamp == t && string.Compare(a.Id, id) < 0));
        }

        var limit = Math.Max(1, query.Limit);
        var rows = await q.OrderByDescending(a => a.Timestamp).ThenByDescending(a => a.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var next = rows.Count > limit ? Cursor(rows[limit - 1].Timestamp, rows[limit - 1].Id) : null;
        return new Page<AuditEntry>([.. rows.Take(limit).Select(a => new AuditEntry
        {
            Id = Guid.ParseExact(a.Id, "N"), Timestamp = Time(a.Timestamp), Actor = a.Actor, Source = a.Source, Action = a.Action,
            Target = a.Target, Arguments = a.Arguments, Result = a.Result, Succeeded = a.Succeeded,
        })], next);
    }

    // ---------------------------------------------------------------- approvals

    public Task SaveApprovalAsync(ApprovalRequest approval, CancellationToken cancellationToken) => InTransactionAsync(async () =>
    {
        var (id, state, json) = (approval.Id, (int)approval.State, JsonSerializer.Serialize(approval));
        Task<int> UpdateAsync() => Db.Set<ApprovalRow>().Where(a => a.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, state).SetProperty(a => a.Json, json), cancellationToken);
        return await UpdateAsync() == 1
               || await TryInsertAsync(new ApprovalRow { Id = id, State = state, Json = json }, cancellationToken)
               || await UpdateAsync() == 1;
    }, cancellationToken);

    public async Task<ApprovalRequest?> GetApprovalAsync(long id, CancellationToken cancellationToken)
        => await Db.Set<ApprovalRow>().AsNoTracking().Where(a => a.Id == id).Select(a => a.Json).FirstOrDefaultAsync(cancellationToken) is { } json
            ? JsonSerializer.Deserialize<ApprovalRequest>(json)
            : null;

    public async Task<Page<ApprovalRequest>> QueryApprovalsAsync(ApprovalQuery query, CancellationToken cancellationToken)
    {
        var q = Db.Set<ApprovalRow>().AsNoTracking();
        if (query.State is { } state)
        {
            var s = (int)state;
            q = q.Where(a => a.State == s);
        }

        if (query.Cursor is { } cursor)
        {
            var before = long.Parse(cursor, CultureInfo.InvariantCulture);
            q = q.Where(a => a.Id < before);
        }

        var limit = Math.Max(1, query.Limit);
        var rows = await q.OrderByDescending(a => a.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var next = rows.Count > limit ? rows[limit - 1].Id.ToString(CultureInfo.InvariantCulture) : null;
        return new Page<ApprovalRequest>([.. rows.Take(limit).Select(a => JsonSerializer.Deserialize<ApprovalRequest>(a.Json)!)], next);
    }

    // ---------------------------------------------------------------- key-value and counters

    public Task<string?> GetValueAsync(string scope, string key, CancellationToken cancellationToken)
        => Db.Set<ValueRow>().AsNoTracking().Where(v => v.Scope == scope && v.Key == key).Select(v => v.Value).FirstOrDefaultAsync(cancellationToken);

    public Task SetValueAsync(string scope, string key, string value, DateTimeOffset? expiresAt, CancellationToken cancellationToken) => InTransactionAsync(async () =>
    {
        long? expires = expiresAt is { } e ? Ticks(e) : null;
        Task<int> UpdateAsync() => Db.Set<ValueRow>().Where(v => v.Scope == scope && v.Key == key)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Value, value).SetProperty(v => v.ExpiresAt, expires), cancellationToken);
        return await UpdateAsync() == 1
               || await TryInsertAsync(new ValueRow { Scope = scope, Key = key, Value = value, ExpiresAt = expires }, cancellationToken)
               || await UpdateAsync() == 1;
    }, cancellationToken);

    public Task<long> IncrementCounterAsync(string key, long delta, DateTimeOffset expiresAt, CancellationToken cancellationToken) => InTransactionAsync(async () =>
    {
        var expires = Ticks(expiresAt);
        var counters = Db.Set<CounterRow>().Where(c => c.Key == key);
        Task<int> UpdateAsync() => counters.ExecuteUpdateAsync(s => s.SetProperty(c => c.Value, c => c.Value + delta).SetProperty(c => c.ExpiresAt, expires), cancellationToken);
        if (await UpdateAsync() == 0 && !await TryInsertAsync(new CounterRow { Key = key, Value = delta, ExpiresAt = expires }, cancellationToken))
        {
            await UpdateAsync();
        }

        // The UPDATE or INSERT holds the row lock until commit, so this reads our own increment.
        return await counters.AsNoTracking().Select(c => c.Value).FirstAsync(cancellationToken);
    }, cancellationToken);

    // ---------------------------------------------------------------- retention

    public async Task<int> PurgeFinishedJobsAsync(DateTimeOffset finishedBefore, IReadOnlyCollection<JobState> states, CancellationToken cancellationToken)
    {
        var t = Ticks(finishedBefore);
        var list = states.ToList();
        var total = 0;
        while (true)
        {
            var ids = await Jobs.Where(j => list.Contains(j.State) && j.FinishedAt < t).OrderBy(j => j.FinishedAt).Select(j => j.Id).Take(500).ToListAsync(cancellationToken);
            if (ids.Count == 0)
            {
                break;
            }

            total += await InTransactionAsync(() => DeleteJobsAsync(ids, cancellationToken), cancellationToken);
        }

        // ponytail: the SPI passes no "now" to the value and counter calls, so expired values and counters are collected here, with the retention delay.
        await Db.Set<ValueRow>().Where(v => v.ExpiresAt < t).ExecuteDeleteAsync(cancellationToken);
        await Db.Set<CounterRow>().Where(c => c.ExpiresAt < t).ExecuteDeleteAsync(cancellationToken);
        return total;
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>Runs <paramref name="work"/> in the DbContext's current transaction, or in a read-committed transaction of its own.</summary>
    private async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        if (Db.Database.CurrentTransaction is not null)
        {
            return await work();
        }

        return await Db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await Db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            var result = await work();
            await transaction.CommitAsync(cancellationToken);
            return result;
        });
    }

    /// <summary>Inserts a row that may hit a unique key; on any failure rolls back to a savepoint (the transaction stays usable) and returns false.</summary>
    private async Task<bool> TryInsertAsync<T>(T row, CancellationToken cancellationToken) where T : class
    {
        var transaction = Db.Database.CurrentTransaction ?? throw new InvalidOperationException("TryInsertAsync runs inside a transaction.");
        await transaction.CreateSavepointAsync(Savepoint, cancellationToken);
        try
        {
            await InsertAsync(row, cancellationToken);
        }
        catch (DbException)
        {
            await transaction.RollbackToSavepointAsync(Savepoint, cancellationToken);
            return false;
        }

        await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken);
        return true;
    }

    /// <summary>A parameterized INSERT built from the model (table, schema, columns, type mappings): writes without the change tracker, so without <c>SaveChanges</c>.</summary>
    private async Task InsertAsync<T>(T row, CancellationToken cancellationToken) where T : class
    {
        var entity = Db.Model.FindEntityType(typeof(T)) ?? throw new InvalidOperationException(
            $"The Cronlyn tables are not in {typeof(TContext).Name}'s model: call modelBuilder.ApplyCronlynConfiguration() in OnModelCreating.");
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        var sql = Db.GetService<ISqlGenerationHelper>();
        var properties = entity.GetProperties().Where(p => p.ValueGenerated == ValueGenerated.Never).ToList();
        await using var command = Db.Database.GetDbConnection().CreateCommand();
        var parameters = properties
            .Select((p, i) => p.GetRelationalTypeMapping().CreateParameter(command, "p" + i.ToString(CultureInfo.InvariantCulture), p.PropertyInfo!.GetValue(row), p.IsNullable))
            .ToArray();
        var text = $"INSERT INTO {sql.DelimitIdentifier(table.Name, table.Schema)} ({string.Join(", ", properties.Select(p => sql.DelimitIdentifier(p.GetColumnName(table)!)))}) "
                   + $"VALUES ({string.Join(", ", parameters.Select(p => sql.GenerateParameterNamePlaceholder(p.ParameterName)))})";
        await Db.Database.ExecuteSqlRawAsync(text, parameters, cancellationToken);
    }

    private static bool IsFinal(JobState state)
        => state is JobState.Succeeded or JobState.Skipped or JobState.Expired or JobState.Cancelled or JobState.DeadLettered;

    private static string Key(JobId id) => id.ToString();

    private static JobId Parse(string id) => new(Guid.ParseExact(id, "N"));

    private static long Ticks(DateTimeOffset time) => time.UtcTicks;

    private static long? Ticks(DateTimeOffset? time) => time?.UtcTicks;

    private static DateTimeOffset Time(long ticks) => new(ticks, TimeSpan.Zero);

    private static DateTimeOffset? Time(long? ticks) => ticks is { } t ? new DateTimeOffset(t, TimeSpan.Zero) : null;

    private static string Cursor(long ticks, string id) => $"{ticks.ToString(CultureInfo.InvariantCulture)}.{id}";

    private static (long Ticks, string Id) ParseCursor(string cursor)
    {
        var dot = cursor.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 && long.TryParse(cursor.AsSpan(0, dot), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            ? (ticks, cursor[(dot + 1)..])
            : throw new ArgumentException($"Invalid cursor '{cursor}'.", nameof(cursor));
    }

    private static JobExecution ToModel(JobRow r) => new()
    {
        Id = Parse(r.Id),
        JobName = r.JobName,
        State = r.State,
        Queue = r.Queue,
        Payload = r.Payload,
        PayloadVersion = r.PayloadVersion,
        CreatedAt = Time(r.CreatedAt),
        DueAt = Time(r.DueAt),
        ExpiresAt = Time(r.ExpiresAt),
        StartedAt = Time(r.StartedAt),
        FinishedAt = Time(r.FinishedAt),
        Attempt = r.Attempt,
        RetryBudgetStart = r.RetryBudgetStart,
        NodeId = r.NodeId,
        CancelRequested = r.CancelRequested,
        IdempotencyKey = r.IdempotencyKey,
        OccurrenceKey = r.OccurrenceKey,
        RecurringJobName = r.RecurringJobName,
        ConcurrencyKey = r.ConcurrencyKey,
        RequiredRoles = JsonSerializer.Deserialize<string[]>(r.RequiredRoles)!,
        Result = r.Result,
        ErrorCode = r.ErrorCode,
        Progress = r.Progress,
        Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(r.Metadata)!,
    };

    private static JobAttempt ToModel(AttemptRow a) => new()
    {
        JobId = Parse(a.JobId),
        Number = a.Number,
        NodeId = a.NodeId,
        StartedAt = Time(a.StartedAt),
        FinishedAt = Time(a.FinishedAt),
        Outcome = a.Outcome,
        CountsTowardRetries = a.CountsTowardRetries,
        ExceptionType = a.ExceptionType,
        ExceptionMessage = a.ExceptionMessage,
        ExceptionDetails = a.ExceptionDetails,
        ErrorCode = a.ErrorCode,
        Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(a.Metadata)!,
    };

    private static RecurringJob ToModel(RecurringJobRow r) => new()
    {
        Name = r.Name,
        Cron = r.Cron,
        TimeZone = r.TimeZone,
        Payload = r.Payload,
        CodeCron = r.CodeCron,
        CodeTimeZone = r.CodeTimeZone,
        IsPaused = r.IsPaused,
        CreatedAt = Time(r.CreatedAt),
        LastOccurrence = Time(r.LastOccurrence),
        UpdatedAt = Time(r.UpdatedAt),
        UpdatedBy = r.UpdatedBy,
    };
}
