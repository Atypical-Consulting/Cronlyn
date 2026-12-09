using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Cronlyn.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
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
/// which keeps a caller's transaction usable), claims lock their rows and skip the rows other nodes hold, and claims of a job name with a
/// concurrency limit are serialized by that name's row in the locks table.
/// </remarks>
internal sealed class EntityFrameworkCoreJobStorage<TContext>(TContext db) : IJobStorage
    where TContext : DbContext
{
    private const string Savepoint = "cronlyn";
    private const string BatchSavepoint = "cronlyn_batch";

    /// <summary>The prefix of a recurring job's row in the locks table (a recurring job's name has no <c>/</c>).</summary>
    private const string RecurringLock = "recurring/";

    internal TContext Db { get; } = db;

    private IQueryable<JobRow> Jobs => Db.Set<JobRow>().AsNoTracking();

    /// <summary>
    /// The jobs, skipping on SQL Server the rows other transactions hold (without read-committed snapshot, a read waits for them), for the
    /// periodic reads that re-check what they find or run again next cycle: a job a claim holds is no longer a candidate anyway.
    /// </summary>
    private IQueryable<JobRow> JobsReadPast
    {
        get
        {
            if (Dialect != SqlDialect.SqlServer)
            {
                return Jobs;
            }

            var sql = "SELECT * FROM " + Mapping<JobRow>().Table + " WITH (READPAST)"; // identifier from the model
            return Db.Set<JobRow>().FromSqlRaw(sql).AsNoTracking();
        }
    }

    public async Task PingAsync(CancellationToken cancellationToken)
        => await Db.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken);

    // ---------------------------------------------------------------- jobs

    /// <remarks>
    /// A job without occurrence key, idempotency key, tenant, tags or overlap check is one INSERT, atomic by itself: it runs without a transaction of
    /// its own (one round trip instead of the INSERT and its COMMIT, plus a BEGIN on most providers). The others read before they write.
    /// </remarks>
    public Task<EnqueueResult> EnqueueAsync(NewJob job, CancellationToken cancellationToken)
        => job is { OccurrenceKey: null, IdempotencyKey: null, Tenant: null, Tags.Count: 0 } && !(job.Overlap is not null and not OverlapPolicy.Allow && job.RecurringJobName is not null) && job.PendingOccurrenceOf is null
            ? EnqueueCoreAsync(job, cancellationToken)
            : InTransactionAsync(() => EnqueueCoreAsync(job, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<EnqueueResult>> EnqueueBatchAsync(IReadOnlyList<NewJob> jobs, CancellationToken cancellationToken)
    {
        var ids = new HashSet<JobId>();
        if (jobs.FirstOrDefault(j => !ids.Add(j.Id)) is { } repeated)
        {
            throw new InvalidOperationException($"Job {repeated.Id} appears twice in the batch; nothing was stored.");
        }

        // Inside the caller's transaction, a savepoint undoes the batch alone; in our own, a failure rolls the whole transaction back.
        var ambient = Db.Database.CurrentTransaction;
        return InTransactionAsync<IReadOnlyList<EnqueueResult>>(async () =>
        {
            if (ambient is not null)
            {
                await ambient.CreateSavepointAsync(BatchSavepoint, cancellationToken);
            }

            try
            {
                // 1,000 ids per query: a fan-out of 60,000 branches stays under every database's limit on parameters (SQL Server 2,100, SQLite 32,766).
                foreach (var keys in jobs.Select(j => Key(j.Id)).Chunk(1000))
                {
                    if (await Jobs.Where(j => keys.Contains(j.Id)).Select(j => j.Id).FirstOrDefaultAsync(cancellationToken) is { } existing)
                    {
                        throw new InvalidOperationException($"Job {existing} already exists; nothing was stored.");
                    }
                }

                var results = new List<EnqueueResult>(jobs.Count);
                foreach (var job in jobs)
                {
                    results.Add(await EnqueueCoreAsync(job, cancellationToken));
                }

                if (ambient is not null)
                {
                    await ambient.ReleaseSavepointAsync(BatchSavepoint, cancellationToken);
                }

                return results;
            }
            catch when (ambient is not null)
            {
                await ambient.RollbackToSavepointAsync(BatchSavepoint, CancellationToken.None);
                throw;
            }
        }, cancellationToken);
    }

    private async Task<EnqueueResult> EnqueueCoreAsync(NewJob job, CancellationToken cancellationToken)
    {
        // The marker first: it is cleared also when the occurrence is already stored (a node that took over a stale marker).
        if (PendingOccurrence(job) is { } pending)
        {
            var (name, at) = pending;
            await Db.Set<RecurringJobRow>().Where(r => r.Name == name && r.PendingOccurrence == at)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.PendingOccurrence, (long?)null).SetProperty(r => r.PendingSince, (long?)null), cancellationToken);
        }

        if (job.OccurrenceKey is { } occurrence && await FindByOccurrenceAsync(occurrence, cancellationToken) is { } existingOccurrence)
        {
            return new EnqueueResult(existingOccurrence, false);
        }

        var id = Key(job.Id);
        if (job.IdempotencyKey is { } key && await ClaimIdempotencyKeyAsync(job, id, key, cancellationToken) is { } existingKey)
        {
            return new EnqueueResult(existingKey, false);
        }

        var (skipped, cancelled) = job.State != JobState.Skipped ? await OverlapsAsync(job, cancellationToken) : (false, 0);
        var state = skipped ? JobState.Skipped : job.State;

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
            Tenant = job.Tenant,
            Overlap = job.Overlap,
            RequiredRoles = JsonSerializer.Serialize(job.RequiredRoles),
            Metadata = JsonSerializer.Serialize(job.Metadata),
            Tags = JsonSerializer.Serialize(job.Tags),
        };

        if (job.Tenant is { } tenant)
        {
            foreach (var name in (string[])[tenant, ""])
            {
                if (!await Db.Set<TenantRow>().AsNoTracking().AnyAsync(t => t.Queue == job.Queue && t.Tenant == name, cancellationToken))
                {
                    await TryInsertAsync(new TenantRow { Queue = job.Queue, Tenant = name }, cancellationToken); // false: another node inserted it
                }
            }
        }

        if (job.OccurrenceKey is null)
        {
            await InsertAsync(row, cancellationToken);
        }
        else if (!await TryInsertAsync(row, cancellationToken))
        {
            // Another node inserted the same occurrence first: the idempotency key this job claimed must not point at a job never inserted.
            if (job.IdempotencyKey is { } claimed)
            {
                await Db.Set<IdempotencyRow>().Where(k => k.JobName == job.JobName && k.Key == claimed && k.JobId == id).ExecuteDeleteAsync(cancellationToken);
            }

            return new EnqueueResult(await FindByOccurrenceAsync(job.OccurrenceKey, cancellationToken)
                ?? throw new InvalidOperationException($"Could not insert the job for occurrence '{job.OccurrenceKey}'."), false, cancelled);
        }

        await InsertTagsAsync(id, job.Tags, cancellationToken);
        return new EnqueueResult(job.Id, true, cancelled);
    }

    /// <summary>
    /// Applies the job's overlap policy to the other jobs of its recurring job: whether the job is to be inserted Skipped, and how many waiting
    /// jobs it cancelled. CancelPrevious cancels the waiting ones, then asks the running ones to stop, each row as it is when its UPDATE reaches
    /// it (a job claimed before the first UPDATE gets the request from the second).
    /// </summary>
    private async Task<(bool Skipped, int Cancelled)> OverlapsAsync(NewJob job, CancellationToken cancellationToken)
    {
        if (job.RecurringJobName is not { } name || job.Overlap is null or OverlapPolicy.Allow)
        {
            return (false, 0);
        }

        var others = Jobs.Where(j => j.RecurringJobName == name);
        if (job.Overlap is OverlapPolicy.Skip)
        {
            return (await others.AnyAsync(j => j.State == JobState.Running, cancellationToken), 0);
        }

        // BufferOne and CancelPrevious read the waiting jobs, then insert one: at READ COMMITTED, two enqueues would both see none and both insert.
        await LockAsync(RecurringLock + name, cancellationToken);
        switch (job.Overlap)
        {
            case OverlapPolicy.BufferOne:
                return (await others.AnyAsync(j => j.State == JobState.Running, cancellationToken)
                        && await others.AnyAsync(j => j.Overlap == OverlapPolicy.BufferOne && (j.State == JobState.Scheduled || j.State == JobState.Enqueued), cancellationToken), 0);
            default: // CancelPrevious
                long? at = Ticks(job.CreatedAt);
                var cancelled = await Db.Set<JobRow>()
                    .Where(j => j.RecurringJobName == name && (j.State == JobState.Scheduled || j.State == JobState.Enqueued))
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Cancelled).SetProperty(j => j.FinishedAt, at), cancellationToken);
                await Db.Set<JobRow>()
                    .Where(j => j.RecurringJobName == name && j.State == JobState.Running)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.CancelRequested, true), cancellationToken);
                return (false, cancelled);
        }
    }

    /// <summary>
    /// The recurring job and occurrence (UTC ticks) whose pending marker the job clears: its <see cref="NewJob.PendingOccurrenceOf"/>, and the
    /// instant read back from its occurrence key, checked against <see cref="Engine.ScheduleMath.OccurrenceKey"/>.
    /// </summary>
    private static (string Name, long At)? PendingOccurrence(NewJob job)
    {
        if (job.PendingOccurrenceOf is not { } name || job.OccurrenceKey is not { } key || !key.StartsWith(name + "@", StringComparison.Ordinal)
            || !DateTimeOffset.TryParse(key.AsSpan(name.Length + 1), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            || Engine.ScheduleMath.OccurrenceKey(name, at) != key)
        {
            return null;
        }

        return (name, at.UtcTicks);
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

            if (holder.CreatedAt >= windowStart && (!job.Debounce || await DebounceAsync(holder.JobId, job, cancellationToken)))
            {
                return Parse(holder.JobId);
            }

            // The holder is older than the window (or, debounced, already started): take the key over, unless another enqueue just did.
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

    public async Task<bool> UpdatePendingJobAsync(
        JobId jobId, DateTimeOffset? dueAt, string? payload, int payloadVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        var t = Ticks(now);
        long? due = dueAt is { } d ? Math.Max(Ticks(d), t) : null;
        JobState? state = dueAt is null ? null : due > t ? JobState.Scheduled : JobState.Enqueued;
        return await Db.Set<JobRow>()
            .Where(j => j.Id == id && (j.State == JobState.Scheduled || j.State == JobState.Enqueued))
            .ExecuteUpdateAsync(s =>
            {
                if (due is { } dueTicks)
                {
                    s.SetProperty(j => j.DueAt, dueTicks);
                    s.SetProperty(j => j.State, state!.Value);
                }

                if (payload is not null)
                {
                    s.SetProperty(j => j.Payload, payload);
                    s.SetProperty(j => j.PayloadVersion, payloadVersion);
                }
            }, cancellationToken) == 1;
    }

    /// <summary>Gives the holder the new job's payload, due time and tags if it has not started; false when it has (a claim won the row first).</summary>
    private async Task<bool> DebounceAsync(string holderId, NewJob job, CancellationToken cancellationToken)
    {
        var (payload, version, due, state, expires, concurrencyKey) = (job.Payload, job.PayloadVersion, Ticks(job.DueAt), job.State, Ticks(job.ExpiresAt), job.ConcurrencyKey);
        var tags = JsonSerializer.Serialize(job.Tags);
        var updated = await Db.Set<JobRow>()
            .Where(j => j.Id == holderId && (j.State == JobState.Scheduled || j.State == JobState.Enqueued))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Payload, payload)
                .SetProperty(j => j.PayloadVersion, version)
                .SetProperty(j => j.DueAt, due)
                .SetProperty(j => j.State, state)
                .SetProperty(j => j.ExpiresAt, expires)
                .SetProperty(j => j.ConcurrencyKey, concurrencyKey)
                .SetProperty(j => j.Tags, tags), cancellationToken) == 1;
        if (updated)
        {
            await Db.Set<TagRow>().Where(t => t.JobId == holderId).ExecuteDeleteAsync(cancellationToken);
            await InsertTagsAsync(holderId, job.Tags, cancellationToken);
        }

        return updated;
    }

    /// <summary>Inserts the tag rows of a job (none for a job without tags). Call inside the transaction that writes the job.</summary>
    private Task InsertTagsAsync(string jobId, IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken)
        => tags.Count == 0 ? Task.CompletedTask : InsertManyAsync([.. tags.Select(t => new TagRow { JobId = jobId, Key = t.Key, Value = t.Value })], cancellationToken);

    public async Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        var row = await Jobs.FirstOrDefaultAsync(j => j.Id == id, cancellationToken);
        return row is null ? null : ToModel(row);
    }

    public async Task<IReadOnlyList<JobExecution>> GetJobsAsync(IReadOnlyCollection<JobId> jobIds, CancellationToken cancellationToken)
    {
        var ids = jobIds.Select(Key).Distinct(StringComparer.Ordinal).ToList();
        var rows = ids.Count == 0 ? [] : await Jobs.Where(j => ids.Contains(j.Id)).ToListAsync(cancellationToken);
        return [.. rows.Select(ToModel)];
    }

    public async Task<IReadOnlyList<JobAttempt>> GetAttemptsAsync(JobId jobId, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        var rows = await Db.Set<AttemptRow>().AsNoTracking().Where(a => a.JobId == id).OrderBy(a => a.Number).ToListAsync(cancellationToken);
        return [.. rows.Select(ToModel)];
    }

    public async Task<IReadOnlyList<JobEvent>> ReadChangesAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken)
    {
        // Three sources name the jobs to load: attempts started, attempts ended, jobs finished, the first `take` of each. A row can name no
        // change (the end of a released or throttled attempt, a job that finished with its attempt), so the page is read again with twice the
        // rows until it holds `limit` changes or no source has more: a short page means no more changes.
        var t = Ticks(since);
        var attempts = Db.Set<AttemptRow>().AsNoTracking();
        for (var take = limit; ; take *= 2)
        {
            List<(string Id, long At)>[] sources =
            [
                [.. (await attempts.Where(a => a.StartedAt >= t).OrderBy(a => a.StartedAt).Take(take).Select(a => new { a.JobId, a.StartedAt }).ToListAsync(cancellationToken)).Select(r => (r.JobId, r.StartedAt))],
                [.. (await attempts.Where(a => a.FinishedAt >= t).OrderBy(a => a.FinishedAt).Take(take).Select(a => new { a.JobId, a.FinishedAt }).ToListAsync(cancellationToken)).Select(r => (r.JobId, r.FinishedAt!.Value))],
                [.. (await Jobs.Where(j => j.FinishedAt >= t).OrderBy(j => j.FinishedAt).Take(take).Select(j => new { j.Id, j.FinishedAt }).ToListAsync(cancellationToken)).Select(r => (r.Id, r.FinishedAt!.Value))],
            ];
            var changes = new List<JobEvent>();
            foreach (var chunk in sources.SelectMany(s => s.Select(r => r.Id)).Distinct(StringComparer.Ordinal).Chunk(500)) // under every provider's parameter limit
            {
                var jobs = await Jobs.Where(j => chunk.Contains(j.Id)).ToListAsync(cancellationToken);
                var byJob = (await attempts.Where(a => chunk.Contains(a.JobId)).ToListAsync(cancellationToken)).ToLookup(a => a.JobId, StringComparer.Ordinal);
                changes.AddRange(jobs.SelectMany(j => JobChanges.Of(ToModel(j), [.. byJob[j.Id].Select(ToModel)], since)));
            }

            // A full source can leave out jobs whose changes come before the later changes of the jobs it loaded: keep only the changes up to
            // the earliest last row of a full source.
            var full = sources.Where(s => s.Count == take).ToList();
            if (full.Count == 0)
            {
                return JobChanges.Page(changes, limit);
            }

            var last = full.Min(s => s[^1].At);
            changes.RemoveAll(c => c.At.UtcTicks > last);
            if (changes.Count >= limit)
            {
                return JobChanges.Page(changes, limit);
            }
        }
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

    /// <summary>One GROUP BY over the Enqueued range of the (State, Queue, DueAt, Id) index.</summary>
    public async Task<IReadOnlyList<QueueBacklog>> GetBacklogAsync(CancellationToken cancellationToken)
    {
        var groups = await Jobs.Where(j => j.State == JobState.Enqueued)
            .GroupBy(j => new { j.JobName, j.Queue })
            .Select(g => new { g.Key.JobName, g.Key.Queue, Count = g.LongCount(), OldestDueAt = g.Min(j => j.DueAt) })
            .ToListAsync(cancellationToken);
        return [.. groups.Select(g => new QueueBacklog(g.JobName, g.Queue, g.Count, Time(g.OldestDueAt)))];
    }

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

        if (query.NodeId is { } nodeId)
        {
            q = q.Where(j => j.NodeId == nodeId);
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

        if (query.Tags is { } tags)
        {
            // Exact on every provider: the tag columns have a binary collation where the default ignores case (ApplyCronlynConfiguration).
            var rows = Db.Set<TagRow>().AsNoTracking();
            foreach (var (key, value) in tags)
            {
                q = q.Where(j => rows.Any(t => t.JobId == j.Id && t.Key == key && t.Value == value));
            }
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
        await Db.Set<TagRow>().Where(t => ids.Contains(t.JobId)).ExecuteDeleteAsync(cancellationToken);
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
        var candidates = await JobsReadPast.Where(j => (j.State == JobState.Scheduled || j.State == JobState.Enqueued) && j.ExpiresAt <= t)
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

    public async Task<JobLease?> TryAcquireAsync(AcquireRequest request, CancellationToken cancellationToken)
        => await AcquireBatchAsync(request, 1, cancellationToken) is [var lease, ..] ? lease : null;

    /// <remarks>
    /// Candidates are read with row locks that skip the rows other nodes hold (<c>FOR UPDATE SKIP LOCKED</c>; <c>UPDLOCK, READPAST</c> on SQL Server),
    /// so concurrent nodes claim different jobs without waiting for each other, then claimed with one UPDATE and one INSERT. A job name with a
    /// concurrency limit is claimed only by the node holding that name's lock row (taken the same way, never waited for, so never a deadlock):
    /// the running counts it reads cannot grow until it commits. A job enqueued with <c>BufferOne</c> or <c>CancelPrevious</c> is claimed the
    /// same way under its recurring job's lock row, and only while no job of that recurring job is running (one per batch).
    /// </remarks>
    public async Task<IReadOnlyList<JobLease>> AcquireBatchAsync(AcquireRequest request, int maxJobs, CancellationToken cancellationToken)
    {
        var hasTenants = false;
        if (Dialect is SqlDialect.SqlServer or SqlDialect.MySql && request.Queues.Count == 1 && request.JobNames.Count > 0 && maxJobs > 0
            && Db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null)
        {
            (var leases, hasTenants) = await Db.Database.CreateExecutionStrategy().ExecuteAsync(() => ClaimPlainAsync(request, maxJobs, cancellationToken));
            if (leases is not null)
            {
                return leases;
            }
        }

        return await AcquireInTransactionAsync(request, maxJobs, hasTenants, cancellationToken);
    }

    /// <summary>The claim in a transaction of its own (or the caller's); <paramref name="hasTenants"/>: the only queue is known to have tenant rows.</summary>
    private Task<IReadOnlyList<JobLease>> AcquireInTransactionAsync(AcquireRequest request, int maxJobs, bool hasTenants, CancellationToken cancellationToken)
        => InTransactionAsync<IReadOnlyList<JobLease>>(async () =>
    {
        var now = Ticks(request.Now);
        var names = request.JobNames.ToHashSet(StringComparer.Ordinal);
        var limits = request.Limits.Where(l => names.Contains(l.Key)).ToDictionary(l => l.Key, l => l.Value, StringComparer.Ordinal);
        var running = new Dictionary<(string Name, string? Key), int>();
        var locked = new HashSet<string>(StringComparer.Ordinal);
        var idle = new HashSet<string>(StringComparer.Ordinal); // recurring jobs locked by this claim with no running job
        var busy = new HashSet<string>(StringComparer.Ordinal); // recurring jobs with a running job, locked by another node, or claimed in this batch
        var leases = new List<JobLease>();

        bool RolesAllow(JobRow job) => job.RequiredRoles == "[]" || JsonSerializer.Deserialize<string[]>(job.RequiredRoles)!.All(request.Roles.Contains);

        // False when the job's name is limited and saturated, or its lock is held by another node (the name is then left out of this call).
        async Task<bool> LimitsAllowAsync(JobRow job)
        {
            if (!limits.TryGetValue(job.JobName, out var limit))
            {
                return true;
            }

            var name = job.JobName;
            if (!locked.Contains(name))
            {
                if (!await TryLockAsync(name, cancellationToken))
                {
                    names.Remove(name);
                    return false;
                }

                locked.Add(name);
                var counts = await Jobs.Where(j => j.State == JobState.Running && j.JobName == name)
                    .GroupBy(j => j.ConcurrencyKey).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
                foreach (var count in counts)
                {
                    running[(name, count.Key)] = count.Count;
                }
            }

            if (limit.MaxConcurrency is { } max && running.Where(r => r.Key.Name == name).Sum(r => r.Value) >= max)
            {
                names.Remove(name);
                return false;
            }

            if (job.ConcurrencyKey is { } key && limit.MaxPerKey is { } maxPerKey && running.GetValueOrDefault((name, key)) >= maxPerKey)
            {
                return false;
            }

            running[(name, job.ConcurrencyKey)] = running.GetValueOrDefault((name, job.ConcurrencyKey)) + 1;
            return true;
        }

        // False when the recurring job of a BufferOne or CancelPrevious job has a running job, is being claimed by another node, or had a job
        // claimed in this batch.
        async Task<bool> RecurringIdleAsync(string recurring)
        {
            if (busy.Contains(recurring))
            {
                return false;
            }

            if (idle.Contains(recurring))
            {
                return true;
            }

            if (!await TryLockAsync(RecurringLock + recurring, cancellationToken)
                || await Jobs.AnyAsync(j => j.RecurringJobName == recurring && j.State == JobState.Running, cancellationToken))
            {
                busy.Add(recurring);
                return false;
            }

            idle.Add(recurring);
            return true;
        }

        async Task<bool> AllowedAsync(JobRow job)
        {
            var recurring = job.Overlap is OverlapPolicy.BufferOne or OverlapPolicy.CancelPrevious ? job.RecurringJobName : null;
            if (!names.Contains(job.JobName) || !RolesAllow(job) || (recurring is not null && !await RecurringIdleAsync(recurring)) || !await LimitsAllowAsync(job))
            {
                return false;
            }

            if (recurring is not null)
            {
                busy.Add(recurring);
            }

            return true;
        }

        // Claims up to `most` jobs of a queue without tenants, in (DueAt, Id) order, a page of candidates at a time. False when its first read
        // found nothing: the queue is empty, or it has tenants (that read finds nothing once the queue has held a job with a tenant).
        async Task<bool> ClaimFromAsync(string queue, int most)
        {
            var claimed = 0;
            (long Due, string Id)? after = null;
            while (claimed < most && names.Count > 0)
            {
                var take = most - claimed;
                var (page, exhausted) = Page(await LockCandidatesAsync(queue, names, request.Roles, now, [new CandidatePart(null, after)], take, cancellationToken, unlessTenants: after is null), take);
                if (after is null && page.Count == 0)
                {
                    return false;
                }

                var chosen = new List<JobRow>();
                foreach (var job in page)
                {
                    if (chosen.Count < take && await AllowedAsync(job))
                    {
                        chosen.Add(job);
                    }
                }

                var leased = await ClaimAsync(chosen, request.NodeId, now, cancellationToken);
                leases.AddRange(leased);
                claimed += leased.Count;
                if (exhausted)
                {
                    break;
                }

                after = (page[^1].DueAt, page[^1].Id);
            }

            return true;
        }

        // A queue that never held a job with a tenant (no tenant rows) is claimed in due order, read straight away; the tenants of a queue
        // are read only when that first read finds nothing, so a busy queue without tenants costs no read of them.
        foreach (var queue in request.Queues)
        {
            if (leases.Count >= maxJobs || names.Count == 0)
            {
                break;
            }

            if (!hasTenants && await ClaimFromAsync(queue, maxJobs - leases.Count))
            {
                continue;
            }

            var turns = await Db.Set<TenantRow>().AsNoTracking().Where(t => t.Queue == queue).ToDictionaryAsync(t => t.Tenant, t => t.Turn, StringComparer.Ordinal, cancellationToken);
            if (turns.Count == 0)
            {
                continue;
            }

            // Round-robin: one job at a time from the tenant served least recently; a tenant with nothing claimable leaves the round. The
            // candidates come in pages, one statement for every tenant that has run out of them, each page about an equal share of what is
            // left to claim; the rows locked and not claimed are released when the transaction ends.
            var turn = turns.Values.Max();
            var served = new SortedDictionary<string, long>(StringComparer.Ordinal);
            var round = turns.Keys.ToList();
            var buffers = round.ToDictionary(t => t, _ => new Queue<JobRow>(), StringComparer.Ordinal);
            var after = new Dictionary<string, (long Due, string Id)>(StringComparer.Ordinal);
            var exhausted = new HashSet<string>(StringComparer.Ordinal);
            var chosen = new List<JobRow>();
            while (leases.Count + chosen.Count < maxJobs && names.Count > 0 && round.Count > 0)
            {
                var tenant = round.OrderBy(t => turns[t]).ThenBy(t => t, StringComparer.Ordinal).First();
                if (buffers[tenant].Count == 0 && !exhausted.Contains(tenant))
                {
                    var dry = round.Where(t => buffers[t].Count == 0 && !exhausted.Contains(t)).ToList();
                    var take = (maxJobs - leases.Count - chosen.Count + round.Count - 1) / round.Count;
                    var parts = dry.Select(t => new CandidatePart(t, after.TryGetValue(t, out var a) ? a : null)).ToList();
                    var rows = (await LockCandidatesAsync(queue, names, request.Roles, now, parts, take, cancellationToken)).ToLookup(r => r.Tenant ?? "", StringComparer.Ordinal);
                    foreach (var t in dry)
                    {
                        var (page, done) = Page(rows[t], take);
                        page.ForEach(buffers[t].Enqueue);
                        if (done)
                        {
                            exhausted.Add(t);
                        }
                        else
                        {
                            after[t] = (page[^1].DueAt, page[^1].Id);
                        }
                    }
                }

                if (!buffers[tenant].TryDequeue(out var job))
                {
                    round.Remove(tenant);
                    continue;
                }

                if (await AllowedAsync(job))
                {
                    chosen.Add(job);
                    turns[tenant] = served[tenant] = ++turn;
                }
            }

            leases.AddRange(await ClaimAsync(chosen, request.NodeId, now, cancellationToken));
            if (served.Count > 0)
            {
                await SetTurnsAsync(queue, served, cancellationToken);
            }
        }

        return leases;
    }, cancellationToken);

    /// <summary>
    /// The claim of a single queue in a transaction opened and ended in SQL, so in fewer round trips than <see cref="AcquireInTransactionAsync"/>:
    /// SQL Server sends one batch (the candidates, their claim and attempts, the commit, then the claimed rows), MySQL two commands (open the
    /// transaction and read the candidates; claim them, insert their attempts and commit). It claims only when every candidate it would take
    /// needs no check under a lock: no concurrency limit, no <c>BufferOne</c> or <c>CancelPrevious</c>, and on SQL Server no required role
    /// (MySQL checks them exactly here). Otherwise it rolls back and returns no leases, and the caller claims in a transaction of its own;
    /// HasTenants then says the queue has tenant rows, so that claim goes straight to the round robin.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Identifiers from the model, values as parameters.")]
    private async Task<(IReadOnlyList<JobLease>? Leases, bool HasTenants)> ClaimPlainAsync(AcquireRequest request, int maxJobs, CancellationToken cancellationToken)
    {
        var queue = request.Queues[0];
        var now = Ticks(request.Now);
        var names = request.JobNames.ToHashSet(StringComparer.Ordinal);
        var limited = request.Limits.Keys.Where(names.Contains).ToHashSet(StringComparer.Ordinal);
        var helper = Db.GetService<ISqlGenerationHelper>();
        var (table, column) = Table<JobRow>();
        var (tenants, tenantColumn) = Table<TenantRow>();
        var mySql = Dialect == SqlDialect.MySql;
        var (candidates, args) = CandidatesSql(queue, names, request.Roles, now, [new CandidatePart(null, null)], maxJobs, unlessTenants: mySql);
        if (mySql)
        {
            // The connection stays open from the first command to the second: the transaction lives on it.
            await Db.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                var open = "SET TRANSACTION ISOLATION LEVEL READ COMMITTED; START TRANSACTION; " + candidates;
                var rows = await Db.Set<JobRow>().FromSqlRaw(open, [.. args]).AsNoTracking().ToListAsync(cancellationToken);
                var (page, _) = Page(rows, maxJobs);
                if (page.Count == 0)
                {
                    // Nothing claimable, or the queue has tenants (the read finds nothing then): ends the transaction and tells which.
                    var commit = $"COMMIT; SELECT COUNT(*) AS {helper.DelimitIdentifier("Value")} FROM {tenants} WHERE {tenantColumn(nameof(TenantRow.Queue))} = {{0}}";
                    var count = await Db.Database.SqlQueryRaw<int>(commit, queue).ToListAsync(cancellationToken);
                    return count[0] == 0 ? ([], false) : (null, true);
                }

                if (!page.All(j => names.Contains(j.JobName) && !limited.Contains(j.JobName)
                                   && (j.RequiredRoles == "[]" || JsonSerializer.Deserialize<string[]>(j.RequiredRoles)!.All(request.Roles.Contains))
                                   && !(j.Overlap is OverlapPolicy.BufferOne or OverlapPolicy.CancelPrevious && j.RecurringJobName is not null)))
                {
                    await Db.Database.ExecuteSqlRawAsync("ROLLBACK", cancellationToken);
                    return (null, false);
                }

                // ponytail: the COMMIT rides with the claim, so ClaimAsync's count check (rows not locked: never seen) fires after the commit.
                return (await ClaimAsync(page, request.NodeId, now, cancellationToken, ";\nCOMMIT"), false);
            }
            catch
            {
                try
                {
                    await Db.Database.ExecuteSqlRawAsync("ROLLBACK", CancellationToken.None);
                }
                catch (Exception e) when (e is DbException or InvalidOperationException)
                {
                    // The connection is broken: the server rolls the transaction back when it drops.
                }

                throw;
            }
            finally
            {
                await Db.Database.CloseConnectionAsync();
            }
        }

        string P(object value)
        {
            args.Add(value);
            return "{" + (args.Count - 1).ToString(CultureInfo.InvariantCulture) + "}";
        }

        // Status (an output parameter, read once the rows are): 0 claimed (maybe nothing), 1 a candidate needs a check, 2 the queue has tenants.
        using var factory = Db.Database.GetDbConnection().CreateCommand();
        var status = factory.CreateParameter();
        status.ParameterName = "cronlyn_status";
        status.DbType = DbType.Int32;
        status.Direction = ParameterDirection.Output;
        var s = P(status);
        var id = column(nameof(JobRow.Id));
        var dueAt = column(nameof(JobRow.DueAt));
        var jobName = column(nameof(JobRow.JobName));
        var attempt = column(nameof(JobRow.Attempt));

        // A plain candidate: a name of this node (compared exactly, as the collation may not), no required role, no BufferOne or
        // CancelPrevious, no concurrency limit.
        var plain = $"{jobName} COLLATE Latin1_General_100_BIN2 IN ({string.Join(", ", names.Select(P))}) AND {column(nameof(JobRow.RequiredRoles))} = {P("[]")}"
                    + $" AND NOT ({column(nameof(JobRow.Overlap))} IN ({P((int)OverlapPolicy.BufferOne)}, {P((int)OverlapPolicy.CancelPrevious)}) AND {column(nameof(JobRow.RecurringJobName))} IS NOT NULL)"
                    + (limited.Count > 0 ? $" AND {jobName} NOT IN ({string.Join(", ", limited.Select(P))})" : "");
        var idType = Db.Model.FindEntityType(typeof(JobRow))!.FindProperty(nameof(JobRow.Id))!.GetColumnType();
        var (insertAttempts, _) = InsertAttemptsSql($"{table} WITH (ROWLOCK, READPAST) WHERE {id} IN (SELECT Id FROM @c)", P);

        // XACT_ABORT rolls back on any error, a cancelled command included; it is set back after the commit, for a connection the caller keeps open. The claimed rows are read after the commit, as the batch's only
        // result set: an error before it fails the command, where one after it could go unseen. The rows are the node's now (Running).
        var batch = $"""
            SET XACT_ABORT ON;
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            DECLARE @c TABLE (Id {idType} NOT NULL PRIMARY KEY, Plain bit NOT NULL);
            DECLARE @n int;
            SET {s} = 0;
            BEGIN TRANSACTION;
            IF EXISTS (SELECT 1 FROM {tenants} WHERE {tenantColumn(nameof(TenantRow.Queue))} = {P(queue)})
                SET {s} = 2;
            ELSE
            BEGIN
                INSERT INTO @c (Id, Plain) SELECT TOP ({P(maxJobs)}) {id}, CASE WHEN {plain} THEN 1 ELSE 0 END FROM ({candidates}) AS u ORDER BY {dueAt}, {id};
                IF EXISTS (SELECT 1 FROM @c WHERE Plain = 0)
                    SET {s} = 1;
                ELSE IF EXISTS (SELECT 1 FROM @c)
                BEGIN
                    UPDATE {table} WITH (ROWLOCK, READPAST) SET {column(nameof(JobRow.State))} = {P((int)JobState.Running)}, {column(nameof(JobRow.NodeId))} = {P(request.NodeId)}, {column(nameof(JobRow.StartedAt))} = {P(now)}, {column(nameof(JobRow.FinishedAt))} = NULL, {attempt} = {attempt} + 1 WHERE {id} IN (SELECT Id FROM @c);
                    SET @n = @@ROWCOUNT;
                    IF @n <> (SELECT COUNT(*) FROM @c)
                        THROW 50000, N'Claimed fewer jobs than were locked: the rows were not locked.', 1;
                    {insertAttempts};
                END
            END
            IF {s} = 0 COMMIT TRANSACTION; ELSE ROLLBACK TRANSACTION;
            SET XACT_ABORT OFF;
            SELECT j.* FROM @c AS c INNER JOIN {table} AS j WITH (FORCESEEK) ON j.{id} = c.Id WHERE {s} = 0 ORDER BY j.{dueAt}, j.{id};
            """;
        var claimed = await Db.Set<JobRow>().FromSqlRaw(batch, [.. args]).AsNoTracking().ToListAsync(cancellationToken);
        return (int)status.Value! switch
        {
            0 => ([.. claimed.Select(j => new JobLease(ToModel(j), request.NodeId, j.Attempt))], false),
            1 => (null, false),
            _ => (null, true),
        };
    }

    /// <summary>
    /// The INSERT of the attempts of jobs just claimed, read back from <paramref name="from"/> (a table and its WHERE): the other columns
    /// take a new attempt's values, as the returned parameters, written with <paramref name="placeholder"/> (a parameter belongs to one command).
    /// </summary>
    private (string Sql, List<DbParameter> Defaults) InsertAttemptsSql(string from, Func<DbParameter, string> placeholder)
    {
        var column = Mapping<JobRow>().Column;
        var attempts = Mapping<AttemptRow>();
        var fromJob = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(AttemptRow.JobId)] = column(nameof(JobRow.Id)),
            [nameof(AttemptRow.Number)] = column(nameof(JobRow.Attempt)),
            [nameof(AttemptRow.NodeId)] = column(nameof(JobRow.NodeId)),
            [nameof(AttemptRow.StartedAt)] = column(nameof(JobRow.StartedAt)),
        };
        var (_, defaults) = InsertCommand([new AttemptRow()], "a");
        var values = string.Join(", ", attempts.Inserted.Select((p, i) => fromJob.TryGetValue(p.Name, out var c) ? c : placeholder(defaults[i])));
        return ($"{attempts.InsertInto[..^"VALUES ".Length]}SELECT {values} FROM {from}", defaults);
    }

    /// <summary>The candidates of one tenant (<c>""</c>: the jobs without one; null: every job of the queue), after a cursor.</summary>
    private readonly record struct CandidatePart(string? Tenant, (long Due, string Id)? After);

    /// <summary>
    /// Of the rows one part returned, the first <paramref name="take"/> in (DueAt, Id) order, and whether they are all it has: each state
    /// returned fewer rows than asked, so every claimable row after the cursor is among them (then they are all kept).
    /// </summary>
    private static (List<JobRow> Page, bool Exhausted) Page(IEnumerable<JobRow> rows, int take)
    {
        var merged = rows.OrderBy(j => j.DueAt).ThenBy(j => j.Id, StringComparer.Ordinal).ToList();
        var enqueued = merged.Count(j => j.State == JobState.Enqueued);
        var exhausted = enqueued < take && merged.Count - enqueued < take;
        return (exhausted ? merged : merged.GetRange(0, take), exhausted);
    }

    /// <summary>Saves the turns of the tenants served in one command, tenant by tenant in name order, so that two nodes never wait for each other's rows in opposite orders.</summary>
    private Task<int> SetTurnsAsync(string queue, SortedDictionary<string, long> served, CancellationToken cancellationToken)
    {
        var (table, column) = Table<TenantRow>();
        var args = new List<object> { queue };
        var sql = new StringBuilder();
        foreach (var (tenant, last) in served)
        {
            args.Add(last);
            args.Add(tenant);
            sql.Append(CultureInfo.InvariantCulture,
                $"UPDATE {table} SET {column(nameof(TenantRow.Turn))} = {{{args.Count - 2}}} WHERE {column(nameof(TenantRow.Queue))} = {{0}} AND {column(nameof(TenantRow.Tenant))} = {{{args.Count - 1}}};\n");
        }

        return Db.Database.ExecuteSqlRawAsync(sql.ToString(), args, cancellationToken);
    }

    /// <summary>
    /// Up to <paramref name="take"/> claimable jobs of each part and each state (Enqueued, and Scheduled already due but not promoted yet: two
    /// index ranges in (DueAt, Id) order), locked for this transaction, in one statement; rows other nodes hold are skipped. Jobs that need a
    /// role the node lacks are left out in SQL, so that it never locks, and hides from the nodes that could run them, rows it cannot claim.
    /// With <c>unlessTenants</c>, it reads nothing if the queue has tenant rows (it has held a job with a tenant).
    /// </summary>
    private Task<List<JobRow>> LockCandidatesAsync(string queue, IReadOnlyCollection<string> names, IReadOnlyCollection<string> roles, long now, IReadOnlyList<CandidatePart> parts, int take, CancellationToken cancellationToken, bool unlessTenants = false)
    {
        var (sql, args) = CandidatesSql(queue, names, roles, now, parts, take, unlessTenants);
        return Db.Set<JobRow>().FromSqlRaw(sql, [.. args]).AsNoTracking().ToListAsync(cancellationToken);
    }

    /// <summary>The statement of <see cref="LockCandidatesAsync"/>, its values as <c>{n}</c> placeholders into the returned list (which callers may extend).</summary>
    private (string Sql, List<object> Args) CandidatesSql(string queue, IReadOnlyCollection<string> names, IReadOnlyCollection<string> roles, long now, IReadOnlyList<CandidatePart> parts, int take, bool unlessTenants)
    {
        var mapping = Mapping<JobRow>();
        var (table, column) = (mapping.Table, mapping.Column);
        var args = new List<object>();
        string P(object value)
        {
            args.Add(value);
            return "{" + (args.Count - 1).ToString(CultureInfo.InvariantCulture) + "}";
        }

        var where = $"{column(nameof(JobRow.Queue))} = {P(queue)}"
                    + $" AND {column(nameof(JobRow.JobName))} IN ({string.Join(", ", names.Select(P))})"
                    + $" AND ({column(nameof(JobRow.ExpiresAt))} IS NULL OR {column(nameof(JobRow.ExpiresAt))} > {P(now)})";

        // RequiredRoles is a JSON array: removing the node's roles (as JSON strings, quotes escaped, so they match whole) and the commas leaves
        // "[]" when the node has every role. A case-insensitive collation can let more rows through; RolesAllow checks them exactly.
        var requiredRoles = column(nameof(JobRow.RequiredRoles));
        foreach (var role in roles)
        {
            requiredRoles = $"REPLACE({requiredRoles}, {P(JsonSerializer.Serialize(role))}, {P("")})";
        }

        where += $" AND REPLACE({requiredRoles}, {P(",")}, {P("")}) = {P("[]")}";
        if (unlessTenants)
        {
            var (tenants, tenantColumn) = Table<TenantRow>();
            where += $" AND NOT EXISTS (SELECT 1 FROM {tenants} WHERE {tenantColumn(nameof(TenantRow.Queue))} = {P(queue)})";
        }

        var state = column(nameof(JobRow.State));
        var dueAt = column(nameof(JobRow.DueAt));
        var id = column(nameof(JobRow.Id));
        var limit = P(take);
        (string State, string Extra)[] ranges = [(P((int)JobState.Enqueued), ""), (P((int)JobState.Scheduled), $" AND {dueAt} <= {P(now)}")];
        var selects = new List<string>();
        foreach (var part in parts)
        {
            // The claim index is named, not left to the optimizer: on another index (the job names) the plan would read and sort every job of
            // those names, and keep each row it read locked until commit, so the other nodes would skip them all and claim nothing (#48).
            var index = mapping.Index(part.Tenant is null ? "State,Queue,DueAt,Id" : "State,Queue,Tenant,DueAt,Id");
            var partWhere = where;
            if (part.Tenant is { } tenant)
            {
                partWhere += tenant.Length == 0 ? $" AND {column(nameof(JobRow.Tenant))} IS NULL" : $" AND {column(nameof(JobRow.Tenant))} = {P(tenant)}";
            }

            if (part.After is { } a)
            {
                var afterDue = P(a.Due);
                partWhere += $" AND ({dueAt} > {afterDue} OR ({dueAt} = {afterDue} AND {id} > {P(a.Id)}))";
            }

            foreach (var range in ranges)
            {
                var filter = $"{state} = {range.State} AND {partWhere}{range.Extra}";
                selects.Add(Dialect switch
                {
                    // INDEX and FORCESEEK keep the plan on a seek of the claim index, in order: a scan and a sort would lock every waiting job.
                    SqlDialect.SqlServer => $"SELECT TOP ({limit}) * FROM {table} WITH (UPDLOCK, ROWLOCK, READPAST, INDEX({index}), FORCESEEK) WHERE {filter} ORDER BY {dueAt}, {id}",
                    SqlDialect.MySql => $"SELECT * FROM {table} FORCE INDEX ({index}) WHERE {filter} ORDER BY {dueAt}, {id} LIMIT {limit} FOR UPDATE SKIP LOCKED",
                    SqlDialect.PostgreSql => $"SELECT * FROM {table} WHERE {filter} ORDER BY {dueAt}, {id} LIMIT {limit} FOR UPDATE SKIP LOCKED",
                    _ => $"SELECT * FROM {table} WHERE {filter} ORDER BY {dueAt}, {id} LIMIT {limit}",
                });
            }
        }

        // Each range keeps its own ORDER BY, LIMIT and lock inside a derived table; UNION ALL sends them all in one round trip.
        return (string.Join(" UNION ALL ", selects.Select((select, i) => string.Create(CultureInfo.InvariantCulture, $"SELECT * FROM ({select}) AS c{i}"))), args);
    }

    /// <summary>
    /// Takes the lock row of a limited job name for this transaction, without waiting: false when another node holds it. SQLite has no row
    /// locks; its UPDATE takes the database's write lock, which serializes every writer anyway.
    /// </summary>
    private async Task<bool> TryLockAsync(string name, CancellationToken cancellationToken)
    {
        if (Dialect == SqlDialect.Other)
        {
            return await Db.Set<LockRow>().Where(l => l.Name == name).ExecuteUpdateAsync(s => s.SetProperty(l => l.Version, l => l.Version + 1), cancellationToken) == 1
                   || await TryInsertAsync(new LockRow { Name = name }, cancellationToken);
        }

        var (table, column) = Table<LockRow>();
        var sql = Dialect == SqlDialect.SqlServer
            ? $"SELECT * FROM {table} WITH (UPDLOCK, ROWLOCK, READPAST) WHERE {column(nameof(LockRow.Name))} = {{0}}"
            : $"SELECT * FROM {table} WHERE {column(nameof(LockRow.Name))} = {{0}} FOR UPDATE SKIP LOCKED";
        if ((await Db.Set<LockRow>().FromSqlRaw(sql, name).AsNoTracking().ToListAsync(cancellationToken)).Count == 1) // not composed: the SQL runs as written
        {
            return true;
        }

        // Skipped because another node holds it, or not created yet: the first claim of a limited name creates its row (and holds it until commit).
        return !await Db.Set<LockRow>().AsNoTracking().AnyAsync(l => l.Name == name, cancellationToken)
               && await TryInsertAsync(new LockRow { Name = name }, cancellationToken);
    }

    /// <summary>
    /// Takes a lock row for this transaction like <see cref="TryLockAsync"/>, but waits for the node that holds it: an enqueue must see what
    /// the other one wrote, where a claim can skip the job and take another.
    /// </summary>
    private async Task LockAsync(string name, CancellationToken cancellationToken)
    {
        if (Dialect == SqlDialect.Other)
        {
            await TryLockAsync(name, cancellationToken); // SQLite's UPDATE waits for the database's write lock
            return;
        }

        var (table, column) = Table<LockRow>();
        var sql = Dialect == SqlDialect.SqlServer
            ? $"SELECT * FROM {table} WITH (UPDLOCK, ROWLOCK) WHERE {column(nameof(LockRow.Name))} = {{0}}"
            : $"SELECT * FROM {table} WHERE {column(nameof(LockRow.Name))} = {{0}} FOR UPDATE";
        for (var i = 0; i < 3; i++)
        {
            // Not composed: the SQL runs as written. A row another node is inserting fails our insert once it commits; the next SELECT waits.
            if ((await Db.Set<LockRow>().FromSqlRaw(sql, name).AsNoTracking().ToListAsync(cancellationToken)).Count == 1
                || await TryInsertAsync(new LockRow { Name = name }, cancellationToken))
            {
                return;
            }
        }

        throw new InvalidOperationException($"Could not take the lock '{name}'.");
    }

    /// <summary>Moves the chosen rows (locked by this transaction, except on SQLite) to Running and starts their attempts.</summary>
    private async Task<IReadOnlyList<JobLease>> ClaimAsync(List<JobRow> chosen, string nodeId, long now, CancellationToken cancellationToken, string then = "")
    {
        if (chosen.Count == 0)
        {
            return [];
        }

        if (Dialect == SqlDialect.Other)
        {
            // No row locks: one conditional UPDATE per job, which another connection may have claimed since the read.
            var claimable = Db.Set<JobRow>().Where(j => (j.State == JobState.Enqueued || (j.State == JobState.Scheduled && j.DueAt <= now)) && (j.ExpiresAt == null || j.ExpiresAt > now));
            var claimed = new List<JobRow>();
            foreach (var job in chosen)
            {
                if (await claimable.Where(j => j.Id == job.Id && j.Attempt == job.Attempt).ExecuteUpdateAsync(s => Running(s, nodeId, now), cancellationToken) == 1)
                {
                    claimed.Add(job);
                }
            }

            chosen = claimed;
        }
        else
        {
            // By primary key only: the rows are locked by this transaction and were claimable when locked. The UPDATE and the INSERT of the
            // attempts go in one command (one round trip), 100 jobs at a time; its count is the sum of both statements'. The text depends only
            // on the number of keys, padded to a power of two (the last key repeated, at most 100), and the attempts are inserted from the rows
            // just updated rather than from a VALUES list: a handful of texts serve every batch size, so SQL Server compiles a plan for each
            // once instead of once per batch size.
            var (table, column) = Table<JobRow>();
            var helper = Db.GetService<ISqlGenerationHelper>();
            var id = column(nameof(JobRow.Id));
            var attempt = column(nameof(JobRow.Attempt));

            // READPAST on SQL Server: if it scans instead of seeking the keys, it skips the rows other nodes hold instead of waiting for
            // them while they wait for this transaction's rows (a deadlock). Its own locked rows are never skipped.
            var hint = Dialect == SqlDialect.SqlServer ? " WITH (ROWLOCK, READPAST)" : "";
            var chunks = chosen.Chunk(100).ToList();
            foreach (var chunk in chunks)
            {
                var size = Math.Min(100, (int)BitOperations.RoundUpToPowerOf2((uint)chunk.Length));
                var keys = string.Join(", ", Enumerable.Range(3, size).Select(i => "{" + i.ToString(CultureInfo.InvariantCulture) + "}"));
                var update = $"UPDATE {table}{hint} SET {column(nameof(JobRow.State))} = {{0}}, "
                             + $"{column(nameof(JobRow.NodeId))} = {{1}}, {column(nameof(JobRow.StartedAt))} = {{2}}, {column(nameof(JobRow.FinishedAt))} = NULL, "
                             + $"{attempt} = {attempt} + 1 WHERE {id} IN ({keys})";

                var (insert, defaults) = InsertAttemptsSql($"{table}{hint} WHERE {id} IN ({keys})", p => helper.GenerateParameterNamePlaceholder(p.ParameterName));
                var sql = update + ";\n" + insert + (chunk == chunks[^1] ? then : ""); // identifiers from the model, values as parameters
                object[] ids = [.. chunk.Select(j => j.Id), .. Enumerable.Repeat(chunk[^1].Id, size - chunk.Length)];
                var count = await Db.Database.ExecuteSqlRawAsync(sql, [(int)JobState.Running, nodeId, now, .. ids, .. defaults], cancellationToken);
                if (count != 2 * chunk.Length)
                {
                    throw new InvalidOperationException($"Claimed {count - chunk.Length} of {chunk.Length} locked jobs: the rows were not locked.");
                }
            }

            return [.. chosen.Select(Leased)];
        }

        await InsertManyAsync(chosen.Select(j => new AttemptRow { JobId = j.Id, Number = j.Attempt + 1, NodeId = nodeId, StartedAt = now }).ToList(), cancellationToken);
        return [.. chosen.Select(Leased)];

        JobLease Leased(JobRow j)
        {
            j.State = JobState.Running;
            j.NodeId = nodeId;
            j.StartedAt = now;
            j.FinishedAt = null;
            j.Attempt++;
            return new JobLease(ToModel(j), nodeId, j.Attempt);
        }
    }

    private static void Running(UpdateSettersBuilder<JobRow> s, string nodeId, long now) => s
        .SetProperty(j => j.State, JobState.Running)
        .SetProperty(j => j.NodeId, nodeId)
        .SetProperty(j => j.StartedAt, now)
        .SetProperty(j => j.FinishedAt, (long?)null)
        .SetProperty(j => j.Attempt, j => j.Attempt + 1);

    public Task<bool> CompleteAttemptAsync(JobLease lease, AttemptCompletion completion, CancellationToken cancellationToken)
        => Dialect != SqlDialect.Other && completion.FollowUpJobs.Count == 0 && JobChanges.MetadataOf(completion) is not { Count: > 0 }
           && Db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null
            ? CompleteInOneCommandAsync(lease, completion, cancellationToken)
            : CompleteInTransactionAsync(lease, completion, cancellationToken);

    /// <summary>
    /// The plain completion (no follow-up job, no metadata merge, no caller transaction) as one command, so one round trip: the fenced UPDATE
    /// of the job and the UPDATE of its attempt, the second only when the first matched. PostgreSQL: one statement (a data-modifying CTE);
    /// MySQL: one multi-table UPDATE; SQL Server: both UPDATEs in a transaction of the batch's own (XACT_ABORT rolls it back on any error).
    /// A lease always has its attempt row (the claim inserts it with the lease), so the count is non-zero exactly when the job was completed.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Identifiers from the model, values as parameters.")]
    private async Task<bool> CompleteInOneCommandAsync(JobLease lease, AttemptCompletion completion, CancellationToken cancellationToken)
    {
        var jobs = Mapping<JobRow>();
        var attempts = Mapping<AttemptRow>();
        var sql = Db.GetService<ISqlGenerationHelper>();
        using var factory = Db.Database.GetDbConnection().CreateCommand();
        var parameters = new List<DbParameter>();
        var id = Key(lease.Job.Id);
        var finished = Ticks(completion.FinishedAt);
        var mysql = Dialect == SqlDialect.MySql;
        var (j, a) = mysql ? ("j.", "a.") : ("", ""); // MySQL qualifies the columns of its two tables; the others cannot in SET

        var jobSets = new List<string>
        {
            Eq<JobRow>(j, nameof(JobRow.State), completion.NewState),
            Eq<JobRow>(j, nameof(JobRow.FinishedAt), IsFinal(completion.NewState) ? finished : null),
            Eq<JobRow>(j, nameof(JobRow.Result), completion.Result),
            Eq<JobRow>(j, nameof(JobRow.ErrorCode), completion.ErrorCode),
        };
        if (completion.NextDueAt is { } due)
        {
            jobSets.Add(Eq<JobRow>(j, nameof(JobRow.DueAt), Ticks(due)));
        }

        var fenced = string.Join(" AND ", Eq<JobRow>(j, nameof(JobRow.Id), id), Eq<JobRow>(j, nameof(JobRow.State), JobState.Running),
            Eq<JobRow>(j, nameof(JobRow.NodeId), lease.NodeId), Eq<JobRow>(j, nameof(JobRow.Attempt), lease.Attempt));
        var attemptSets = string.Join(", ",
            Eq<AttemptRow>(a, nameof(AttemptRow.FinishedAt), finished),
            Eq<AttemptRow>(a, nameof(AttemptRow.Outcome), completion.Outcome),
            Eq<AttemptRow>(a, nameof(AttemptRow.CountsTowardRetries), completion.CountsTowardRetries),
            Eq<AttemptRow>(a, nameof(AttemptRow.ExceptionType), completion.ExceptionType),
            Eq<AttemptRow>(a, nameof(AttemptRow.ExceptionMessage), completion.ExceptionMessage),
            Eq<AttemptRow>(a, nameof(AttemptRow.ExceptionDetails), completion.ExceptionDetails),
            Eq<AttemptRow>(a, nameof(AttemptRow.ErrorCode), completion.ErrorCode));
        var setJob = string.Join(", ", jobSets);
        var text = Dialect switch
        {
            SqlDialect.MySql => $"UPDATE {jobs.Table} AS j INNER JOIN {attempts.Table} AS a ON a.{attempts.Column(nameof(AttemptRow.JobId))} = j.{jobs.Column(nameof(JobRow.Id))} "
                                + $"AND a.{attempts.Column(nameof(AttemptRow.Number))} = j.{jobs.Column(nameof(JobRow.Attempt))} SET {setJob}, {attemptSets} WHERE {fenced}",
            SqlDialect.PostgreSql => $"WITH j AS (UPDATE {jobs.Table} SET {setJob} WHERE {fenced} RETURNING 1) UPDATE {attempts.Table} SET {attemptSets} WHERE {AttemptKey()} AND EXISTS (SELECT 1 FROM j)",
            _ => $"SET XACT_ABORT ON;\nBEGIN TRANSACTION;\nUPDATE {jobs.Table} SET {setJob} WHERE {fenced};\nIF @@ROWCOUNT = 1 UPDATE {attempts.Table} SET {attemptSets} WHERE {AttemptKey()};\nCOMMIT TRANSACTION;",
        };
        return await Db.Database.ExecuteSqlRawAsync(text, parameters, cancellationToken) > 0;

        string AttemptKey() => string.Join(" AND ", Eq<AttemptRow>("", nameof(AttemptRow.JobId), id), Eq<AttemptRow>("", nameof(AttemptRow.Number), lease.Attempt));

        // "column = parameter", the parameter typed from the model (value converters included).
        string Eq<T>(string alias, string property, object? value) where T : class
        {
            var p = Db.Model.FindEntityType(typeof(T))!.FindProperty(property)!;
            var parameter = p.GetRelationalTypeMapping().CreateParameter(factory, "c" + parameters.Count.ToString(CultureInfo.InvariantCulture), value, p.IsNullable);
            parameters.Add(parameter);
            return $"{alias}{Mapping<T>().Column(property)} = {sql.GenerateParameterNamePlaceholder(parameter.ParameterName)}";
        }
    }

    private Task<bool> CompleteInTransactionAsync(JobLease lease, AttemptCompletion completion, CancellationToken cancellationToken) => InTransactionAsync(async () =>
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
        if (JobChanges.MetadataOf(completion) is { Count: > 0 } extra)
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
        return await Db.Set<JobRow>()
            .Where(j => j.Id == id && (j.State == JobState.DeadLettered || j.State == JobState.Cancelled || j.State == JobState.Expired || j.State == JobState.Skipped))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Enqueued)
                .SetProperty(j => j.DueAt, t)
                .SetProperty(j => j.RetryBudgetStart, j => j.Attempt)
                .SetProperty(j => j.ErrorCode, (string?)null)
                .SetProperty(j => j.FinishedAt, (long?)null)
                .SetProperty(j => j.ExpiresAt, (long?)null)
                .SetProperty(j => j.CancelRequested, false), cancellationToken) == 1;
    }

    // ---------------------------------------------------------------- nodes

    public async Task<IReadOnlyList<JobId>> HeartbeatAsync(NodeInfo node, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var t = Ticks(now);
        var roles = JsonSerializer.Serialize(node.Roles);
        var queues = node.Queues is null ? null : JsonSerializer.Serialize(node.Queues);
        long? startedAt = node.StartedAt == default ? null : Ticks(node.StartedAt);
        var nodeId = node.NodeId;
        Task<int> UpdateAsync() => Db.Set<NodeRow>().Where(n => n.NodeId == nodeId).ExecuteUpdateAsync(s =>
        {
            s.SetProperty(n => n.Status, NodeStatus.Active);
            s.SetProperty(n => n.LastHeartbeatAt, t);
            s.SetProperty(n => n.Roles, roles);
            s.SetProperty(n => n.Queues, queues);
            if (startedAt is { } started)
            {
                s.SetProperty(n => n.StartedAt, started);
            }
        }, cancellationToken);

        if (await UpdateAsync() == 0)
        {
            await InTransactionAsync(async () =>
            {
                var row = new NodeRow { NodeId = nodeId, Roles = roles, Queues = queues, Status = NodeStatus.Active, StartedAt = startedAt ?? t, LastHeartbeatAt = t };
                return await TryInsertAsync(row, cancellationToken) || await UpdateAsync() == 1;
            }, cancellationToken);
        }

        var ids = await JobsReadPast.Where(j => j.State == JobState.Running && j.NodeId == nodeId && j.CancelRequested).Select(j => j.Id).ToListAsync(cancellationToken);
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
            Queues = n.Queues is null ? null : JsonSerializer.Deserialize<string[]>(n.Queues),
            Status = n.Status,
            StartedAt = Time(n.StartedAt),
            LastHeartbeatAt = Time(n.LastHeartbeatAt),
        })];
    }

    // ---------------------------------------------------------------- recurring jobs

    public async Task<RecurringJob?> GetRecurringJobAsync(string name, CancellationToken cancellationToken)
    {
        var row = await Db.Set<RecurringJobRow>().AsNoTracking().FirstOrDefaultAsync(r => r.Name == name, cancellationToken);
        return row is null ? null : ToModel(row);
    }

    /// <remarks>Ordered by the database's collation of <c>Name</c> (ordinal for the names a recurring job can have on most collations); the cursor is the last name.</remarks>
    public async Task<Page<RecurringJob>> QueryRecurringJobsAsync(string? jobName, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var query = Db.Set<RecurringJobRow>().AsNoTracking();
        if (jobName is not null)
        {
            query = query.Where(r => r.JobName == jobName);
        }

        if (cursor is not null)
        {
            query = query.Where(r => string.Compare(r.Name, cursor) > 0);
        }

        var rows = await query.OrderBy(r => r.Name).Take(limit + 1).ToListAsync(cancellationToken);
        return new Page<RecurringJob>([.. rows.Take(limit).Select(ToModel)], rows.Count > limit ? rows[limit - 1].Name : null);
    }

    public async Task<IReadOnlyList<RecurringJob>> GetDueRecurringJobsAsync(
        DateTimeOffset now, DateTimeOffset staleBefore, IReadOnlyCollection<string> jobNames, int limit, CancellationToken cancellationToken)
    {
        long? n = Ticks(now), stale = Ticks(staleBefore);
        var names = jobNames.ToList();
        var rows = await Db.Set<RecurringJobRow>().AsNoTracking()
            .Where(r => names.Contains(r.JobName!) && ((!r.IsPaused && r.NextDueAt <= n) || r.PendingSince <= stale))
            .OrderBy(r => !r.IsPaused && r.NextDueAt <= n && !(r.PendingSince < r.NextDueAt && r.PendingSince <= stale) ? r.NextDueAt : r.PendingSince)
            .ThenBy(r => r.Name)
            .Take(limit)
            .ToListAsync(cancellationToken);
        return [.. rows.Select(ToModel)];
    }

    public Task<bool> SaveRecurringJobAsync(RecurringJobWrite write, CancellationToken cancellationToken)
    {
        var job = write.Job;
        if (write.ExpectedRevision == 0)
        {
            var row = new RecurringJobRow { Name = job.Name, Revision = 1 };
            Write(row, job);
            return InTransactionAsync(() => TryInsertAsync(row, cancellationToken), cancellationToken);
        }

        var (expected, last) = (write.ExpectedRevision, Ticks(write.ExpectedLastOccurrence));
        var v = new RecurringJobRow();
        Write(v, job);
        return UpdatedAsync(Db.Set<RecurringJobRow>()
            .Where(r => r.Name == job.Name && r.Revision == expected && r.LastOccurrence == last)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.JobName, v.JobName)
                .SetProperty(r => r.Schedule, v.Schedule)
                .SetProperty(r => r.Payload, v.Payload)
                .SetProperty(r => r.Source, v.Source)
                .SetProperty(r => r.SeedFingerprint, v.SeedFingerprint)
                .SetProperty(r => r.IsPaused, v.IsPaused)
                .SetProperty(r => r.PauseReason, v.PauseReason)
                .SetProperty(r => r.PausedBy, v.PausedBy)
                .SetProperty(r => r.PausedAt, v.PausedAt)
                .SetProperty(r => r.CreatedAt, v.CreatedAt)
                .SetProperty(r => r.LastOccurrence, v.LastOccurrence)
                .SetProperty(r => r.NextDueAt, v.NextDueAt)
                .SetProperty(r => r.OccurrenceCount, v.OccurrenceCount)
                .SetProperty(r => r.Revision, expected + 1)
                .SetProperty(r => r.UpdatedAt, v.UpdatedAt)
                .SetProperty(r => r.UpdatedBy, v.UpdatedBy), cancellationToken));
    }

    public Task<bool> TryAdvanceRecurringJobAsync(RecurringJobAdvance advance, CancellationToken cancellationToken)
    {
        var (name, expected) = (advance.Name, advance.ExpectedRevision);
        var (expectedLast, expectedSince) = (Ticks(advance.ExpectedLastOccurrence), Ticks(advance.ExpectedPendingSince));
        var (last, next, pending, since, added) = (Ticks(advance.LastOccurrence), Ticks(advance.NextDueAt), Ticks(advance.PendingOccurrence), Ticks(advance.PendingSince), advance.OccurrencesAdded);
        return UpdatedAsync(Db.Set<RecurringJobRow>()
            .Where(r => r.Name == name && r.Revision == expected && r.LastOccurrence == expectedLast && r.PendingSince == expectedSince)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.LastOccurrence, last)
                .SetProperty(r => r.NextDueAt, next)
                .SetProperty(r => r.PendingOccurrence, pending)
                .SetProperty(r => r.PendingSince, since)
                .SetProperty(r => r.OccurrenceCount, r => r.OccurrenceCount + added), cancellationToken));
    }

    public Task<bool> RemoveRecurringJobAsync(string name, long? expectedRevision, CancellationToken cancellationToken)
    {
        var rows = Db.Set<RecurringJobRow>().Where(r => r.Name == name);
        if (expectedRevision is { } expected)
        {
            rows = rows.Where(r => r.Revision == expected);
        }

        return UpdatedAsync(rows.ExecuteDeleteAsync(cancellationToken));
    }

    private static async Task<bool> UpdatedAsync(Task<int> rows) => await rows == 1;

    /// <summary>Copies a recurring job's definition into a row (not its name, revision or pending marker).</summary>
    private static void Write(RecurringJobRow row, RecurringJob job)
    {
        row.JobName = job.JobName;
        row.Schedule = Engine.ScheduleMath.ToJson(job.Schedule);
        row.Payload = job.Payload;
        row.Source = job.Source;
        row.SeedFingerprint = job.SeedFingerprint;
        row.IsPaused = job.IsPaused;
        row.PauseReason = job.PauseReason;
        row.PausedBy = job.PausedBy;
        row.PausedAt = Ticks(job.PausedAt);
        row.CreatedAt = Ticks(job.CreatedAt);
        row.LastOccurrence = Ticks(job.LastOccurrence);
        row.NextDueAt = Ticks(job.NextDueAt);
        row.OccurrenceCount = job.OccurrenceCount;
        row.UpdatedAt = Ticks(job.UpdatedAt);
        row.UpdatedBy = job.UpdatedBy;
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

    public Task<long> IncrementCounterAsync(string key, long delta, DateTimeOffset expiresAt, CancellationToken cancellationToken) => delta == 0
        ? ReadCounterAsync(key, expiresAt, cancellationToken)
        : InTransactionAsync(async () =>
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

    /// <summary>
    /// Adding 0 reads: a missing counter is not stored (a throughput read adds 0 to hundreds of counters no node wrote), an existing one takes the
    /// new expiry, in one statement and no transaction.
    /// </summary>
    private async Task<long> ReadCounterAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var expires = Ticks(expiresAt);
        var counters = Db.Set<CounterRow>().Where(c => c.Key == key);
        return await counters.ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, expires), cancellationToken) == 0
            ? 0
            : await counters.AsNoTracking().Select(c => c.Value).FirstOrDefaultAsync(cancellationToken);
    }

    // ---------------------------------------------------------------- retention

    public async Task<int> PurgeFinishedJobsAsync(DateTimeOffset finishedBefore, IReadOnlyCollection<JobState> states, IReadOnlyCollection<string>? onlyJobNames, IReadOnlyCollection<string>? exceptJobNames, CancellationToken cancellationToken)
    {
        var t = Ticks(finishedBefore);
        var list = states.ToList();
        var total = 0;
        while (true)
        {
            var due = Jobs.Where(j => list.Contains(j.State) && j.FinishedAt < t);
            if (onlyJobNames is not null)
            {
                var only = onlyJobNames.ToList();
                due = due.Where(j => only.Contains(j.JobName));
            }

            if (exceptJobNames is { Count: > 0 })
            {
                var except = exceptJobNames.ToList();
                due = due.Where(j => !except.Contains(j.JobName));
            }

            var ids = await due.OrderBy(j => j.FinishedAt).Select(j => j.Id).Take(500).ToListAsync(cancellationToken);
            if (ids.Count == 0)
            {
                break;
            }

            total += await InTransactionAsync(() => DeleteJobsAsync(ids, cancellationToken), cancellationToken);
        }

        if (onlyJobNames is not null)
        {
            return total;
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

    /// <summary>
    /// Inserts a row that may hit a unique key; on any failure rolls back to a savepoint (the transaction stays usable) and returns false.
    /// The INSERT goes straight to the connection, past EF Core, which would log the key violation of an expected race (another node inserted
    /// the same key first) as an error. A failure that is not one runs once more through EF Core, which logs it like any failed command.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Identifiers from the model, values as parameters (InsertCommand).")]
    private async Task<bool> TryInsertAsync<T>(T row, CancellationToken cancellationToken) where T : class
    {
        var transaction = Db.Database.CurrentTransaction ?? throw new InvalidOperationException("TryInsertAsync runs inside a transaction.");
        await transaction.CreateSavepointAsync(Savepoint, cancellationToken);
        try
        {
            var (text, parameters) = InsertCommand([row], "p");
            await using var command = Db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = text;
            command.CommandTimeout = Db.Database.GetCommandTimeout() ?? command.CommandTimeout;
            command.Parameters.AddRange(parameters.ToArray());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (DbException)
        {
            await transaction.RollbackToSavepointAsync(Savepoint, cancellationToken);
            if (await KeyTakenAsync(row, cancellationToken))
            {
                return false;
            }

            await transaction.CreateSavepointAsync(Savepoint, cancellationToken); // again: SQL Server no longer finds it after that rollback
            try
            {
                await InsertAsync(row, cancellationToken);
            }
            catch (DbException)
            {
                await transaction.RollbackToSavepointAsync(Savepoint, cancellationToken);
                return false;
            }
        }

        await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken);
        return true;
    }

    /// <summary>Whether a stored row already holds the primary key or a unique index value of <paramref name="row"/> (a key left null holds nothing).</summary>
    private async Task<bool> KeyTakenAsync<T>(T row, CancellationToken cancellationToken) where T : class
    {
        var entity = Db.Model.FindEntityType(typeof(T))!;
        var (table, column) = Table<T>();
        var sql = Db.GetService<ISqlGenerationHelper>();
        using var factory = Db.Database.GetDbConnection().CreateCommand();
        var parameters = new List<DbParameter>();
        var keys = new List<string>();
        foreach (var properties in entity.GetIndexes().Where(i => i.IsUnique).Select(i => i.Properties).Prepend(entity.FindPrimaryKey()!.Properties))
        {
            var values = properties.Cast<IProperty>().Select(p => (Property: p, Value: p.PropertyInfo!.GetValue(row))).ToList();
            if (values.Any(v => v.Value is null))
            {
                continue;
            }

            keys.Add("(" + string.Join(" AND ", values.Select(v =>
            {
                var parameter = v.Property.GetRelationalTypeMapping().CreateParameter(factory, "k" + parameters.Count.ToString(CultureInfo.InvariantCulture), v.Value, v.Property.IsNullable);
                parameters.Add(parameter);
                return $"{column(v.Property.Name)} = {sql.GenerateParameterNamePlaceholder(parameter.ParameterName)}";
            })) + ")");
        }

        var query = $"SELECT COUNT(*) AS {sql.DelimitIdentifier("Value")} FROM {table} WHERE {string.Join(" OR ", keys)}"; // identifiers from the model, values as parameters
        return await Db.Database.SqlQueryRaw<int>(query, [.. parameters]).SingleAsync(cancellationToken) > 0;
    }

    /// <summary>A parameterized INSERT built from the model (table, schema, columns, type mappings): writes without the change tracker, so without <c>SaveChanges</c>.</summary>
    private Task InsertAsync<T>(T row, CancellationToken cancellationToken) where T : class => InsertManyAsync<T>([row], cancellationToken);

    /// <summary>One multi-row INSERT per 100 rows (SQL Server takes at most 2100 parameters).</summary>
    private async Task InsertManyAsync<T>(IReadOnlyList<T> rows, CancellationToken cancellationToken) where T : class
    {
        foreach (var chunk in rows.Chunk(100))
        {
            var (text, parameters) = InsertCommand(chunk, "p");
            await Db.Database.ExecuteSqlRawAsync(text, parameters, cancellationToken);
        }
    }

    /// <summary>The INSERT of <paramref name="rows"/>, its values as parameters typed from the model and named <paramref name="prefix"/> and a number.</summary>
    private (string Sql, List<DbParameter> Parameters) InsertCommand<T>(T[] rows, string prefix) where T : class
    {
        var mapping = Mapping<T>();
        var sql = Db.GetService<ISqlGenerationHelper>();
        using var command = Db.Database.GetDbConnection().CreateCommand();
        var parameters = new List<DbParameter>(rows.Length * mapping.Inserted.Length);
        var text = new StringBuilder(mapping.InsertInto);
        foreach (var row in rows)
        {
            text.Append(parameters.Count == 0 ? "(" : ", (");
            foreach (var p in mapping.Inserted)
            {
                var parameter = p.GetRelationalTypeMapping().CreateParameter(command, prefix + parameters.Count.ToString(CultureInfo.InvariantCulture), p.PropertyInfo!.GetValue(row), p.IsNullable);
                text.Append(parameters.Count % mapping.Inserted.Length == 0 ? "" : ", ").Append(sql.GenerateParameterNamePlaceholder(parameter.ParameterName));
                parameters.Add(parameter);
            }

            text.Append(')');
        }

        return (text.ToString(), parameters); // identifiers from the model, values as parameters
    }

    /// <summary>The delimited table name of <typeparamref name="T"/>, and the delimited column name of each of its properties.</summary>
    private (string Table, Func<string, string> Column) Table<T>() where T : class
    {
        var mapping = Mapping<T>();
        return (mapping.Table, mapping.Column);
    }

    /// <summary>
    /// The mapping of <typeparamref name="T"/> in this DbContext's model, read once per model: names from the model cost more per call than the
    /// statement they go into once the statement is a single round trip. A model belongs to one provider (one SQL generation helper).
    /// </summary>
    private RowMapping Mapping<T>() where T : class => Mappings.GetOrCreateValue(Db.Model).GetOrAdd(typeof(T), static (_, db) =>
    {
        var entity = db.Model.FindEntityType(typeof(T)) ?? throw new InvalidOperationException(
            $"The Cronlyn tables are not in {typeof(TContext).Name}'s model: call modelBuilder.ApplyCronlynConfiguration() in OnModelCreating.");
        var store = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        var sql = db.GetService<ISqlGenerationHelper>();
        var table = sql.DelimitIdentifier(store.Name, store.Schema);
        var columns = entity.GetProperties().ToDictionary(p => p.Name, p => sql.DelimitIdentifier(p.GetColumnName(store)!), StringComparer.Ordinal);
        var indexes = entity.GetIndexes().DistinctBy(IndexKey, StringComparer.Ordinal).ToDictionary(IndexKey, i => sql.DelimitIdentifier(i.GetDatabaseName(store)!), StringComparer.Ordinal);
        var inserted = entity.GetProperties().Where(p => p.ValueGenerated == ValueGenerated.Never).ToArray();
        return new RowMapping(table, columns, indexes, inserted, $"INSERT INTO {table} ({string.Join(", ", inserted.Select(p => columns[p.Name]))}) VALUES ");
    }, Db);

    private static readonly ConditionalWeakTable<IModel, ConcurrentDictionary<Type, RowMapping>> Mappings = [];

    private static string IndexKey(IIndex index) => string.Join(",", index.Properties.Select(p => p.Name));

    /// <summary>A row type's delimited table, column and index names, the properties an INSERT writes and the start of that INSERT.</summary>
    private sealed class RowMapping(string table, Dictionary<string, string> columns, Dictionary<string, string> indexes, IProperty[] inserted, string insertInto)
    {
        public string Table { get; } = table;

        public Func<string, string> Column { get; } = property => columns[property];

        /// <summary>The delimited name of the index on these properties, comma-separated in key order (<c>"State,Queue,DueAt,Id"</c>).</summary>
        public Func<string, string> Index { get; } = properties => indexes[properties];

        public IProperty[] Inserted { get; } = inserted;

        public string InsertInto { get; } = insertInto;
    }

    private enum SqlDialect
    {
        Other,
        PostgreSql,
        SqlServer,
        MySql,
    }

    /// <summary>The locking syntax to use: providers without row locks (SQLite) are <see cref="SqlDialect.Other"/>.</summary>
    private SqlDialect Dialect => Db.Database.ProviderName switch
    {
        "Npgsql.EntityFrameworkCore.PostgreSQL" => SqlDialect.PostgreSql,
        "Microsoft.EntityFrameworkCore.SqlServer" => SqlDialect.SqlServer,
        "MySql.EntityFrameworkCore" or "Pomelo.EntityFrameworkCore.MySql" => SqlDialect.MySql,
        _ => SqlDialect.Other,
    };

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
        Tenant = r.Tenant,
        RequiredRoles = JsonSerializer.Deserialize<string[]>(r.RequiredRoles)!,
        Result = r.Result,
        ErrorCode = r.ErrorCode,
        Progress = r.Progress,
        Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(r.Metadata)!,
        Tags = JsonSerializer.Deserialize<Dictionary<string, string>>(r.Tags)!,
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

    /// <summary>A recurring job from its row.</summary>
    private static RecurringJob ToModel(RecurringJobRow r)
    {
        return new RecurringJob
        {
            Name = r.Name,
            JobName = r.JobName!,
            Schedule = Engine.ScheduleMath.FromJson(r.Schedule!),
            Payload = r.Payload,
            Source = r.Source,
            SeedFingerprint = r.SeedFingerprint,
            IsPaused = r.IsPaused,
            PauseReason = r.PauseReason,
            PausedBy = r.PausedBy,
            PausedAt = Time(r.PausedAt),
            CreatedAt = Time(r.CreatedAt),
            LastOccurrence = Time(r.LastOccurrence),
            NextDueAt = Time(r.NextDueAt),
            PendingOccurrence = Time(r.PendingOccurrence),
            PendingSince = Time(r.PendingSince),
            OccurrenceCount = r.OccurrenceCount,
            Revision = r.Revision,
            UpdatedAt = Time(r.UpdatedAt),
            UpdatedBy = r.UpdatedBy,
        };
    }
}
