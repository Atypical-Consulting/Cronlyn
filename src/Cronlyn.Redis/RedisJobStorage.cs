using System.Globalization;
using System.Text.Json;
using Cronlyn.Storage;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Cronlyn.Redis;

/// <summary>The Redis provider: every atomic operation is one Lua script (see <see cref="RedisScripts"/>); reads are plain commands.</summary>
internal sealed class RedisJobStorage : IJobStorage, IDisposable
{
    private const string P = RedisScripts.Prefix;

    // The scripts' only declared key: it carries the {cronlyn} hash tag, so on Redis Cluster the client sends them to the node of that slot.
    private static readonly RedisKey[] Slot = [P];
    private readonly Lazy<ConnectionMultiplexer> _connection;

    // 1 once this storage has indexed the waiting jobs 0.1 wrote (see IndexWaitingJobsAsync).
    private int _waitingIndexed;

    /// <param name="options">A StackExchange.Redis configuration: one server, a cluster's nodes, or Sentinels with <c>serviceName</c>; TLS, password and so on. Copied, never changed.</param>
    public RedisJobStorage(ConfigurationOptions options)
    {
        _connection = new Lazy<ConnectionMultiplexer>(() =>
        {
            // Not AbortOnConnectFail: the multiplexer keeps reconnecting, and calls fail (the health check turns unhealthy) while Redis is down.
            var copy = options.Clone();
            copy.AbortOnConnectFail = false;
            return ConnectionMultiplexer.Connect(copy);
        });
    }

    private IDatabase Redis => _connection.Value.GetDatabase();

    private Task<RedisResult> EvalAsync(string script, RedisValue[] values) => Redis.ScriptEvaluateAsync(script, Slot, values);

    public void Dispose()
    {
        if (_connection.IsValueCreated)
        {
            _connection.Value.Dispose();
        }
    }

    public Task PingAsync(CancellationToken cancellationToken) => Redis.PingAsync();

    // ---------------------------------------------------------------- jobs

    public async Task<EnqueueResult> EnqueueAsync(NewJob job, CancellationToken cancellationToken)
    {
        var result = (RedisResult[])(await EvalAsync(RedisScripts.Enqueue, [Json(JobArgs(job))]))!;
        return new EnqueueResult(Parse((string)result[0]!), (int)result[1] == 1, result.Length > 2 ? (int)result[2] : 0);
    }

    public async Task<IReadOnlyList<EnqueueResult>> EnqueueBatchAsync(IReadOnlyList<NewJob> jobs, CancellationToken cancellationToken)
    {
        var result = (RedisResult[])(await EvalAsync(RedisScripts.EnqueueBatch, [Json(jobs.Select(JobArgs).ToList())]))!;
        if (result.Length == 1)
        {
            throw new InvalidOperationException($"Job {(string)result[0]!} already exists or appears twice in the batch; nothing was stored.");
        }

        return [.. Enumerable.Range(0, result.Length / 3).Select(i => new EnqueueResult(Parse((string)result[3 * i]!), (int)result[3 * i + 1] == 1, (int)result[3 * i + 2]))];
    }

    private static Dictionary<string, object?> JobArgs(NewJob job) => new(StringComparer.Ordinal)
    {
        ["id"] = Key(job.Id),
        ["name"] = job.JobName,
        ["state"] = Int((int)job.State),
        ["queue"] = job.Queue,
        ["payload"] = job.Payload,
        ["pv"] = Int(job.PayloadVersion),
        ["created"] = Ticks(job.CreatedAt),
        ["cs"] = CreatedScore(job.CreatedAt),
        ["due"] = Ticks(job.DueAt),
        ["expires"] = Ticks(job.ExpiresAt),
        ["idem"] = job.IdempotencyKey,
        ["ws"] = Ticks(job.IdempotencyWindowStart ?? DateTimeOffset.MinValue),
        ["occ"] = job.OccurrenceKey,
        ["rec"] = job.RecurringJobName,
        ["ov"] = job.Overlap is { } overlap ? Int((int)overlap) : null,
        ["pof"] = job.PendingOccurrenceOf,
        ["pat"] = PendingOccurrence(job),
        ["debounce"] = job.Debounce,
        ["ckey"] = job.ConcurrencyKey,
        ["tenant"] = job.Tenant,
        ["roles"] = JsonSerializer.Serialize(job.RequiredRoles),
        ["meta"] = JsonSerializer.Serialize(job.Metadata),
        ["tags"] = JsonSerializer.Serialize(job.Tags),
    };

    public async Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken)
    {
        var hash = await Redis.HashGetAllAsync(P + "job:" + Key(jobId));
        return hash.Length == 0 ? null : ToJob(ToDictionary(hash));
    }

    public async Task<IReadOnlyList<JobExecution>> GetJobsAsync(IReadOnlyCollection<JobId> jobIds, CancellationToken cancellationToken)
    {
        var batch = Redis.CreateBatch();
        var reads = jobIds.Distinct().Select(id => batch.HashGetAllAsync(P + "job:" + Key(id))).ToList();
        batch.Execute();
        var hashes = await Task.WhenAll(reads);
        return [.. hashes.Where(h => h.Length > 0).Select(h => ToJob(ToDictionary(h)))];
    }

    public async Task<IReadOnlyList<JobAttempt>> GetAttemptsAsync(JobId jobId, CancellationToken cancellationToken)
    {
        var id = Key(jobId);
        var count = (int?)await Redis.HashGetAsync(P + "job:" + id, "attempt") ?? 0;
        var hashes = await Task.WhenAll(Enumerable.Range(1, count).Select(n => Redis.HashGetAllAsync($"{P}attempt:{id}:{n}")));
        return [.. hashes.Where(h => h.Length > 0).Select(h => ToAttempt(jobId, ToDictionary(h)))];
    }

    public async Task<Page<JobExecution>> QueryJobsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, query.Limit);
        var cursor = query.Cursor is { } c ? ParseCursor(c) : ((double, string)?)null;
        var items = new List<(JobExecution Job, double Score)>();
        await foreach (var entry in ScanAsync(query, cursor).WithCancellation(cancellationToken))
        {
            items.Add(entry);
            if (items.Count > limit)
            {
                break;
            }
        }

        var next = items.Count > limit ? Cursor(items[limit - 1].Score, Key(items[limit - 1].Job.Id)) : null;
        return new Page<JobExecution>([.. items.Take(limit).Select(i => i.Job)], next);
    }

    public async Task<long> CountJobsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        var indexed = query is { Queue: null, RecurringJobName: null, NodeId: null, DueAtOrBefore: null, CreatedAtOrAfter: null, CreatedBefore: null, Tags: null or { Count: 0 } };
        var onlyStates = indexed && query.JobName is null;
        if (onlyStates)
        {
            if (query.States is null)
            {
                return await Redis.SortedSetLengthAsync(P + "jobs");
            }

            var lengths = await Task.WhenAll(query.States.Distinct().Select(s => Redis.SortedSetLengthAsync(StateKey(s))));
            return lengths.Sum();
        }

        if (indexed && query is { JobName: { } name, States: null })
        {
            return await Redis.SortedSetLengthAsync(P + "jobs:name:" + name);
        }

        // ponytail: other filters (tags included: the smallest tag set) scan the smallest index and filter in memory.
        long count = 0;
        await foreach (var _ in ScanAsync(query, null).WithCancellation(cancellationToken))
        {
            count++;
        }

        return count;
    }

    /// <summary>The jobs matching the query in page order: read from the state, name or global index (by creation time), filtered in memory.</summary>
    private async IAsyncEnumerable<(JobExecution Job, double Score)> ScanAsync(JobQuery query, (double Score, string Id)? cursor)
    {
        var keys = query.Tags is { Count: > 0 } tags ? [await SmallestTagSetAsync(tags)]
            : query.States is { } states ? states.Distinct().Select(StateKey)
            : query.JobName is { } name ? [P + "jobs:name:" + name]
            : [P + "jobs"];
        var desc = !query.OldestFirst;
        var streams = keys.Select(k => SortedSetAsync(k, desc, cursor).GetAsyncEnumerator()).ToList();
        var heads = new List<(IAsyncEnumerator<(string Id, double Score)> Stream, (string Id, double Score) Head)>();
        foreach (var stream in streams)
        {
            if (await stream.MoveNextAsync())
            {
                heads.Add((stream, stream.Current));
            }
        }

        var batch = new List<(string Id, double Score)>();
        while (heads.Count > 0 || batch.Count > 0)
        {
            if (heads.Count > 0)
            {
                // Merge the indexes: take the next entry in page order.
                var best = 0;
                for (var i = 1; i < heads.Count; i++)
                {
                    if (Before(heads[i].Head, heads[best].Head, desc))
                    {
                        best = i;
                    }
                }

                var (stream, head) = heads[best];
                batch.Add(head);
                if (await stream.MoveNextAsync())
                {
                    heads[best] = (stream, stream.Current);
                }
                else
                {
                    heads.RemoveAt(best);
                }
            }

            if (batch.Count < 100 && heads.Count > 0)
            {
                continue;
            }

            var hashes = await Task.WhenAll(batch.Select(e => Redis.HashGetAllAsync(P + "job:" + e.Id)));
            for (var i = 0; i < batch.Count; i++)
            {
                if (hashes[i].Length > 0 && ToJob(ToDictionary(hashes[i])) is var job && Matches(job, query))
                {
                    yield return (job, batch[i].Score);
                }
            }

            batch.Clear();
        }
    }

    /// <summary>The tag set (<c>jobs:tag:{key}:{value}</c>) with the fewest jobs: the scan reads it and checks the other pairs on each job.</summary>
    private async Task<RedisKey> SmallestTagSetAsync(IReadOnlyDictionary<string, string> tags)
    {
        var keys = tags.Select(t => (RedisKey)(P + "jobs:tag:" + t.Key + ":" + t.Value)).ToList();
        var lengths = await Task.WhenAll(keys.Select(k => Redis.SortedSetLengthAsync(k)));
        return keys[Array.IndexOf(lengths, lengths.Min())];
    }

    private static bool Before((string Id, double Score) a, (string Id, double Score) b, bool desc)
    {
        var order = a.Score != b.Score ? a.Score.CompareTo(b.Score) : string.CompareOrdinal(a.Id, b.Id);
        return desc ? order > 0 : order < 0;
    }

    private static bool Matches(JobExecution job, JobQuery query)
        => (query.JobName is null || job.JobName == query.JobName)
           && (query.States is null || query.States.Contains(job.State))
           && (query.Queue is null || job.Queue == query.Queue)
           && (query.RecurringJobName is null || job.RecurringJobName == query.RecurringJobName)
           && (query.NodeId is null || job.NodeId == query.NodeId)
           && (query.DueAtOrBefore is null || job.DueAt <= query.DueAtOrBefore)
           && (query.CreatedAtOrAfter is null || job.CreatedAt >= query.CreatedAtOrAfter)
           && (query.CreatedBefore is null || job.CreatedAt < query.CreatedBefore)
           && (query.Tags is null || query.Tags.All(t => job.Tags.TryGetValue(t.Key, out var value) && value == t.Value));

    /// <summary>A sorted set in score order, then member order, strictly after <paramref name="cursor"/>.</summary>
    private async IAsyncEnumerable<(string Id, double Score)> SortedSetAsync(RedisKey key, bool desc, (double Score, string Id)? cursor)
    {
        var start = cursor?.Score ?? (desc ? double.PositiveInfinity : double.NegativeInfinity);
        var stop = desc ? double.NegativeInfinity : double.PositiveInfinity;
        const int size = 200;
        for (long skip = 0; ; skip += size)
        {
            var entries = await Redis.SortedSetRangeByScoreWithScoresAsync(key, start, stop, Exclude.None, desc ? Order.Descending : Order.Ascending, skip, size);
            // Entries with the same score come in member order; drop those up to the cursor, then sort each page the way Before does.
            foreach (var e in entries.Select(e => ((string)e.Element!, e.Score))
                         .Where(e => cursor is not { } c || e.Score != c.Score || (desc ? string.CompareOrdinal(e.Item1, c.Id) < 0 : string.CompareOrdinal(e.Item1, c.Id) > 0)))
            {
                yield return e;
            }

            if (entries.Length < size)
            {
                yield break;
            }
        }
    }

    public async Task<IReadOnlyList<QueueBacklog>> GetBacklogAsync(CancellationToken cancellationToken)
    {
        var flat = (RedisResult[])(await EvalAsync(RedisScripts.Backlog, []))!;
        return [.. Enumerable.Range(0, flat.Length / 4).Select(i => new QueueBacklog((string)flat[4 * i]!, (string)flat[4 * i + 1]!, (long)flat[4 * i + 2], Time((string)flat[4 * i + 3]!)))];
    }

    public async Task<bool> DeleteJobAsync(JobId jobId, CancellationToken cancellationToken)
        => (int)await EvalAsync(RedisScripts.Delete, [Key(jobId)]) == 1;

    /// <summary>
    /// The most index entries one run of <see cref="RedisScripts.Promote"/>, <see cref="RedisScripts.Expire"/> or <see cref="RedisScripts.CollectExpired"/>
    /// reads (per index), so none blocks Redis for long.
    /// </summary>
    private const int DueBatch = 500;

    public async Task<int> PromoteDueJobsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var moved = 0;
        RedisResult[] run;
        do
        {
            run = (RedisResult[])(await EvalAsync(RedisScripts.Promote, [Ticks(now), DueBatch]))!;
            moved += (int)run[1];
        }
        while ((int)run[0] == DueBatch && !cancellationToken.IsCancellationRequested);

        return moved;
    }

    public async Task<IReadOnlyList<JobId>> ExpireJobsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var expired = new List<JobId>();
        RedisResult[] run;
        do
        {
            run = (RedisResult[])(await EvalAsync(RedisScripts.Expire, [Ticks(now), DueBatch]))!;
            expired.AddRange(run.Skip(1).Select(r => Parse((string)r!)));
        }
        while ((int)run[0] == DueBatch && !cancellationToken.IsCancellationRequested);

        return expired;
    }

    // ---------------------------------------------------------------- leasing

    public async Task<JobLease?> TryAcquireAsync(AcquireRequest request, CancellationToken cancellationToken)
        => await AcquireBatchAsync(request, 1, cancellationToken) is [var lease, ..] ? lease : null;

    public async Task<bool> CompleteAttemptAsync(JobLease lease, AttemptCompletion completion, CancellationToken cancellationToken)
    {
        var args = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Key(lease.Job.Id),
            ["node"] = lease.NodeId,
            ["attempt"] = Int(lease.Attempt),
            ["state"] = Int((int)completion.NewState),
            ["outcome"] = Int((int)completion.Outcome),
            ["finished"] = Ticks(completion.FinishedAt),
            ["due"] = Ticks(completion.NextDueAt),
            ["counts"] = completion.CountsTowardRetries ? "1" : "0",
            ["extype"] = completion.ExceptionType,
            ["exmsg"] = completion.ExceptionMessage,
            ["exdet"] = completion.ExceptionDetails,
            ["err"] = completion.ErrorCode,
            ["result"] = completion.Result,
            ["meta"] = JobChanges.MetadataOf(completion) is { Count: > 0 } meta ? JsonSerializer.Serialize(meta) : null,
            ["follow"] = completion.FollowUpJobs.Select(JobArgs).ToList(),
        };
        return (int)await EvalAsync(RedisScripts.Complete, [Json(args)]) == 1;
    }

    public async Task<CancelResult> RequestCancellationAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken)
        => (CancelResult)(int)await EvalAsync(RedisScripts.Cancel, [Key(jobId), Ticks(now)]);

    public async Task<bool> ReplayAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken)
        => (int)await EvalAsync(RedisScripts.Replay, [Key(jobId), Ticks(now)]) == 1;

    public async Task<bool> UpdatePendingJobAsync(
        JobId jobId, DateTimeOffset? dueAt, string? payload, int payloadVersion, DateTimeOffset now, CancellationToken cancellationToken)
        => (int)await EvalAsync(RedisScripts.UpdatePending, [
            Key(jobId), dueAt is { } due ? Ticks(due) : "", payload ?? "", payload is null ? "0" : "1",
            payloadVersion.ToString(CultureInfo.InvariantCulture), Ticks(now)]) == 1;

    // ---------------------------------------------------------------- nodes

    public async Task<IReadOnlyList<JobId>> HeartbeatAsync(NodeInfo node, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The node's first heartbeat is its start: the place for the one-time upgrade work.
        if (Volatile.Read(ref _waitingIndexed) == 0)
        {
            await IndexWaitingJobsAsync(cancellationToken);
            Volatile.Write(ref _waitingIndexed, 1);
        }

        return Ids(await EvalAsync(RedisScripts.Heartbeat, [
            node.NodeId, JsonSerializer.Serialize(node.Roles), Ticks(now), node.StartedAt == default ? "" : Ticks(node.StartedAt),
            node.Queues is null ? "" : JsonSerializer.Serialize(node.Queues)]));
    }

    public async Task<IReadOnlyList<JobId>> MarkDeadNodesAsync(DateTimeOffset silentSince, DateTimeOffset now, CancellationToken cancellationToken)
        => Ids(await EvalAsync(RedisScripts.MarkDead, [Ticks(silentSince), Ticks(now)]));

    public Task StopNodeAsync(string nodeId, DateTimeOffset now, CancellationToken cancellationToken)
        => EvalAsync(RedisScripts.StopNode, [nodeId]);

    public async Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken)
    {
        var ids = (await Redis.SetMembersAsync(P + "nodes")).Select(v => (string)v!).Order(StringComparer.Ordinal).ToList();
        var hashes = await Task.WhenAll(ids.Select(id => Redis.HashGetAllAsync(P + "node:" + id)));
        return [.. hashes.Where(h => h.Length > 0).Select(h => ToDictionary(h)).Select(h => new NodeInfo
        {
            NodeId = h["id"],
            Roles = JsonSerializer.Deserialize<string[]>(h["roles"])!,
            Queues = h.TryGetValue("queues", out var queues) ? JsonSerializer.Deserialize<string[]>(queues) : null,
            Status = (NodeStatus)int.Parse(h["status"], CultureInfo.InvariantCulture),
            StartedAt = Time(h["started"]),
            LastHeartbeatAt = Time(h["last"]),
        })];
    }

    // ---------------------------------------------------------------- recurring jobs

    public async Task<RecurringJob?> GetRecurringJobAsync(string name, CancellationToken cancellationToken)
    {
        var hash = await Redis.HashGetAllAsync(P + "rec:" + name);
        return hash.Length == 0 ? null : ToRecurring(ToDictionary(hash));
    }

    public async Task<Page<RecurringJob>> QueryRecurringJobsAsync(string? jobName, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var result = (RedisResult[])(await EvalAsync(RedisScripts.QueryRecurring, [jobName ?? "", cursor ?? "", limit]))!;
        var jobs = result.Select(h => ToRecurring(ToDictionary((RedisResult[])h!))).ToList();
        return new Page<RecurringJob>([.. jobs.Take(limit)], jobs.Count > limit ? jobs[limit - 1].Name : null);
    }

    public async Task<IReadOnlyList<RecurringJob>> GetDueRecurringJobsAsync(
        DateTimeOffset now, DateTimeOffset staleBefore, IReadOnlyCollection<string> jobNames, int limit, CancellationToken cancellationToken)
    {
        var args = new Dictionary<string, object?>(StringComparer.Ordinal) { ["names"] = jobNames, ["now"] = Ticks(now), ["stale"] = Ticks(staleBefore), ["limit"] = limit };
        var result = (RedisResult[])(await EvalAsync(RedisScripts.DueRecurring, [Json(args)]))!;

        // The sorted sets compare doubles (to about 13 µs): the exact check and order are made here, on the ticks.
        DateTimeOffset? At(RecurringJob r)
        {
            var due = !r.IsPaused && r.NextDueAt <= now ? r.NextDueAt : null;
            var stale = r.PendingSince <= staleBefore ? r.PendingSince : null;
            return due is null ? stale : stale is null || due < stale ? due : stale;
        }

        return [.. result.Select(h => ToRecurring(ToDictionary((RedisResult[])h!)))
            .Select(r => (Job: r, At: At(r)))
            .Where(r => r.At is not null)
            .OrderBy(r => r.At).ThenBy(r => r.Job.Name, StringComparer.Ordinal)
            .Take(limit)
            .Select(r => r.Job)];
    }

    public async Task<bool> SaveRecurringJobAsync(RecurringJobWrite write, CancellationToken cancellationToken)
    {
        var job = write.Job;
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["name"] = job.Name,
            ["job"] = job.JobName,
            ["sched"] = Engine.ScheduleMath.ToJson(job.Schedule),
            ["payload"] = job.Payload,
            ["src"] = Int((int)job.Source),
            ["fp"] = job.SeedFingerprint,
            ["paused"] = job.IsPaused ? "1" : "0",
            ["reason"] = job.PauseReason,
            ["pausedBy"] = job.PausedBy,
            ["pausedAt"] = Ticks(job.PausedAt),
            ["created"] = Ticks(job.CreatedAt),
            ["last"] = Ticks(job.LastOccurrence),
            ["next"] = Ticks(job.NextDueAt),
            ["count"] = Int(job.OccurrenceCount),
            ["updated"] = Ticks(job.UpdatedAt),
            ["by"] = job.UpdatedBy,
        };
        var args = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = job.Name,
            ["exp"] = write.ExpectedRevision,
            ["last"] = Ticks(write.ExpectedLastOccurrence) ?? "",
            ["fields"] = fields.Where(f => f.Value is not null).ToDictionary(StringComparer.Ordinal),
        };
        return (int)await EvalAsync(RedisScripts.SaveRecurring, [Json(args)]) == 1;
    }

    public async Task<bool> TryAdvanceRecurringJobAsync(RecurringJobAdvance advance, CancellationToken cancellationToken)
    {
        var args = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = advance.Name,
            ["exp"] = advance.ExpectedRevision,
            ["elast"] = Ticks(advance.ExpectedLastOccurrence) ?? "",
            ["esince"] = Ticks(advance.ExpectedPendingSince) ?? "",
            ["last"] = Ticks(advance.LastOccurrence) ?? "",
            ["next"] = Ticks(advance.NextDueAt) ?? "",
            ["pocc"] = Ticks(advance.PendingOccurrence) ?? "",
            ["psince"] = Ticks(advance.PendingSince) ?? "",
            ["added"] = advance.OccurrencesAdded,
        };
        return (int)await EvalAsync(RedisScripts.AdvanceRecurring, [Json(args)]) == 1;
    }

    public async Task<bool> RemoveRecurringJobAsync(string name, long? expectedRevision, CancellationToken cancellationToken)
        => (int)await EvalAsync(RedisScripts.RemoveRecurring, [name, expectedRevision?.ToString(CultureInfo.InvariantCulture) ?? ""]) == 1;

    /// <summary>
    /// The occurrence (UTC ticks) whose pending marker the job clears: the instant read back from its occurrence key, checked against
    /// <see cref="Engine.ScheduleMath.OccurrenceKey"/>; null when the job clears none.
    /// </summary>
    private static string? PendingOccurrence(NewJob job)
        => job.PendingOccurrenceOf is { } name && job.OccurrenceKey is { } key && key.StartsWith(name + "@", StringComparison.Ordinal)
           && DateTimeOffset.TryParse(key.AsSpan(name.Length + 1), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
           && Engine.ScheduleMath.OccurrenceKey(name, at) == key
            ? Ticks(at)
            : null;

    // ---------------------------------------------------------------- logs, progress, audit

    public async Task AppendLogsAsync(IReadOnlyList<ExecutionLogEntry> entries, CancellationToken cancellationToken)
    {
        foreach (var group in entries.GroupBy(e => e.JobId))
        {
            var lines = group.Select(e => (RedisValue)JsonSerializer.Serialize(new LogLine(e.Attempt, e.Timestamp.UtcTicks, e.Level, e.Category, e.Message, e.Exception))).ToArray();
            await Redis.ListRightPushAsync(P + "logs:" + Key(group.Key), lines);
        }
    }

    public async Task<IReadOnlyList<ExecutionLogEntry>> GetLogsAsync(JobId jobId, int? attempt, CancellationToken cancellationToken)
    {
        var lines = await Redis.ListRangeAsync(P + "logs:" + Key(jobId));
        return [.. lines.Select(l => JsonSerializer.Deserialize<LogLine>((string)l!)!)
            .Where(l => attempt is null || l.Attempt == attempt)
            .Select(l => new ExecutionLogEntry
            {
                JobId = jobId, Attempt = l.Attempt, Timestamp = new DateTimeOffset(l.Timestamp, TimeSpan.Zero), Level = l.Level,
                Category = l.Category, Message = l.Message, Exception = l.Exception,
            })];
    }

    private sealed record LogLine(int Attempt, long Timestamp, LogLevel Level, string? Category, string Message, string? Exception);

    public Task SetProgressAsync(JobId jobId, int percent, CancellationToken cancellationToken)
        => EvalAsync(RedisScripts.Progress, [Key(jobId), percent]);

    public async Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        var id = entry.Id.ToString("N");
        var score = entry.Timestamp.UtcTicks;
        var transaction = Redis.CreateTransaction();
        _ = transaction.StringSetAsync(P + "audit:" + id, JsonSerializer.Serialize(entry));
        _ = transaction.SortedSetAddAsync(P + "audit", id, score);
        if (entry.Target is { } target)
        {
            _ = transaction.SortedSetAddAsync(P + "audit:t:" + target, id, score);
        }

        await transaction.ExecuteAsync();
    }

    public async Task<Page<AuditEntry>> QueryAuditAsync(AuditQuery query, CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, query.Limit);
        var cursor = query.Cursor is { } c ? ParseCursor(c) : ((double, string)?)null;
        var key = query.Target is { } target ? P + "audit:t:" + target : P + "audit";

        // ponytail: filters other than the target are applied in memory while scanning the index, newest first; add indexes if audit logs grow huge.
        var matches = new List<(AuditEntry Entry, double Score, string Id)>();
        await foreach (var (id, score) in SortedSetAsync(key, desc: true, cursor).WithCancellation(cancellationToken))
        {
            if (query.Before is { } before && score >= before.UtcTicks)
            {
                continue;
            }

            if (query.AtOrAfter is { } from && score < from.UtcTicks)
            {
                break;
            }

            var value = await Redis.StringGetAsync(P + "audit:" + id);
            if (value.HasValue && JsonSerializer.Deserialize<AuditEntry>((string)value!)! is var entry
                && (query.Actor is null || entry.Actor == query.Actor)
                && (query.Source is null || entry.Source == query.Source)
                && (query.Action is null || entry.Action == query.Action))
            {
                matches.Add((entry, score, id));
                if (matches.Count > limit)
                {
                    break;
                }
            }
        }

        // Ties in the page come in descending member order already; keep the page as the cursor sees it.
        var page = matches.Take(limit).ToList();
        var next = matches.Count > limit ? Cursor(page[^1].Score, page[^1].Id) : null;
        return new Page<AuditEntry>([.. page.Select(m => m.Entry)], next);
    }

    // ---------------------------------------------------------------- approvals

    /// <summary>The request as JSON in <c>approval:{id}</c>, indexed by id in <c>approvals</c> and in the set of its state, <c>approvals:s:{state}</c>.</summary>
    public async Task SaveApprovalAsync(ApprovalRequest approval, CancellationToken cancellationToken)
    {
        var transaction = Redis.CreateTransaction();
        _ = transaction.StringSetAsync(P + "approval:" + approval.Id.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(approval));
        _ = transaction.SortedSetAddAsync(P + "approvals", approval.Id, approval.Id);
        foreach (var state in Enum.GetValues<ApprovalState>())
        {
            _ = state == approval.State
                ? transaction.SortedSetAddAsync(ApprovalStateKey(state), approval.Id, approval.Id)
                : transaction.SortedSetRemoveAsync(ApprovalStateKey(state), approval.Id);
        }

        await transaction.ExecuteAsync();
    }

    public async Task<ApprovalRequest?> GetApprovalAsync(long id, CancellationToken cancellationToken)
        => await Redis.StringGetAsync(P + "approval:" + id.ToString(CultureInfo.InvariantCulture)) is { HasValue: true } json
            ? JsonSerializer.Deserialize<ApprovalRequest>((string)json!)
            : null;

    public async Task<Page<ApprovalRequest>> QueryApprovalsAsync(ApprovalQuery query, CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, query.Limit);
        var before = query.Cursor is { } cursor ? long.Parse(cursor, CultureInfo.InvariantCulture) : double.PositiveInfinity;
        var key = query.State is { } state ? ApprovalStateKey(state) : (RedisKey)(P + "approvals");
        var ids = await Redis.SortedSetRangeByScoreAsync(key, before, double.NegativeInfinity, Exclude.Start, Order.Descending, 0, limit + 1);
        var values = ids.Length == 0 ? [] : await Redis.StringGetAsync([.. ids.Select(id => (RedisKey)(P + "approval:" + (string)id!))]);
        var page = values.Where(v => v.HasValue).Select(v => JsonSerializer.Deserialize<ApprovalRequest>((string)v!)!).ToList();
        var next = ids.Length > limit && page.Count >= limit ? page[limit - 1].Id.ToString(CultureInfo.InvariantCulture) : null;
        return new Page<ApprovalRequest>([.. page.Take(limit)], next);
    }

    private static RedisKey ApprovalStateKey(ApprovalState state) => P + "approvals:s:" + ((int)state).ToString(CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- key-value and counters

    public async Task<string?> GetValueAsync(string scope, string key, CancellationToken cancellationToken)
        => await Redis.HashGetAsync(P + "val:" + scope, key);

    public async Task SetValueAsync(string scope, string key, string value, DateTimeOffset? expiresAt, CancellationToken cancellationToken)
    {
        var transaction = Redis.CreateTransaction();
        _ = transaction.HashSetAsync(P + "val:" + scope, key, value);
        _ = expiresAt is { } expires
            ? transaction.SortedSetAddAsync(P + "valexp", scope + "\n" + key, expires.UtcTicks)
            : transaction.SortedSetRemoveAsync(P + "valexp", scope + "\n" + key);
        await transaction.ExecuteAsync();
    }

    public async Task<long> IncrementCounterAsync(string key, long delta, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        => (long)await EvalAsync(RedisScripts.Increment, [key, delta, Ticks(expiresAt)]);

    // ---------------------------------------------------------------- retention

    public async Task<int> PurgeFinishedJobsAsync(DateTimeOffset finishedBefore, IReadOnlyCollection<JobState> states, CancellationToken cancellationToken)
    {
        var before = Ticks(finishedBefore);
        var stateList = JsonSerializer.Serialize(states.Select(s => Int((int)s)));
        var total = 0;
        for (var offset = 0; ;)
        {
            var result = (RedisResult[])(await EvalAsync(RedisScripts.Purge, [before, stateList, offset]))!;
            int deleted = (int)result[0], scanned = (int)result[1];
            total += deleted;
            offset += scanned - deleted;
            if (scanned < 500)
            {
                break;
            }
        }

        // ponytail: the SPI passes no "now" to the value and counter calls, so expired values and counters are collected here, with the retention delay.
        RedisResult[] run;
        do
        {
            run = (RedisResult[])(await EvalAsync(RedisScripts.CollectExpired, [before, DueBatch]))!;
        }
        while (((int)run[0] == DueBatch || (int)run[1] == DueBatch) && !cancellationToken.IsCancellationRequested);

        return total;
    }

    // ---------------------------------------------------------------- mapping

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static string Key(JobId id) => id.ToString();

    private static JobId Parse(string id) => new(Guid.ParseExact(id, "N"));

    private static string Int(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Ticks(DateTimeOffset time) => time.UtcTicks.ToString(CultureInfo.InvariantCulture);

    private static string? Ticks(DateTimeOffset? time) => time is { } t ? Ticks(t) : null;

    private static DateTimeOffset Time(string ticks) => new(long.Parse(ticks, CultureInfo.InvariantCulture), TimeSpan.Zero);

    private static DateTimeOffset? Time(Dictionary<string, string> hash, string field) => hash.TryGetValue(field, out var v) ? Time(v) : null;

    private static RedisKey StateKey(JobState state) => P + "state:" + Int((int)state);

    private static string Cursor(double score, string id) => $"{score.ToString("R", CultureInfo.InvariantCulture)}_{id}";

    private static (double Score, string Id) ParseCursor(string cursor)
    {
        var sep = cursor.AsSpan().LastIndexOf('_');
        return sep > 0 && double.TryParse(cursor.AsSpan(0, sep), NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
            ? (score, cursor[(sep + 1)..])
            : throw new ArgumentException($"Invalid cursor '{cursor}'.", nameof(cursor));
    }

    private static IReadOnlyList<JobId> Ids(RedisResult result) => [.. ((RedisResult[])result!).Select(r => Parse((string)r!))];

    private static Dictionary<string, string> ToDictionary(HashEntry[] hash) => hash.ToDictionary(e => (string)e.Name!, e => (string)e.Value!, StringComparer.Ordinal);

    private static Dictionary<string, string> ToDictionary(RedisResult[] flat)
    {
        var hash = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < flat.Length; i += 2)
        {
            hash[(string)flat[i]!] = (string)flat[i + 1]!;
        }

        return hash;
    }

    private static int Int(Dictionary<string, string> hash, string field) => int.Parse(hash[field], CultureInfo.InvariantCulture);

    private static JobExecution ToJob(Dictionary<string, string> h) => new()
    {
        Id = Parse(h["id"]),
        JobName = h["name"],
        State = (JobState)Int(h, "state"),
        Queue = h["queue"],
        Payload = h.GetValueOrDefault("payload"),
        PayloadVersion = Int(h, "pv"),
        CreatedAt = Time(h["created"]),
        DueAt = Time(h["due"]),
        ExpiresAt = Time(h, "expires"),
        StartedAt = Time(h, "started"),
        FinishedAt = Time(h, "finished"),
        Attempt = Int(h, "attempt"),
        RetryBudgetStart = Int(h, "budget"),
        NodeId = h.GetValueOrDefault("node"),
        CancelRequested = h["cancel"] == "1",
        IdempotencyKey = h.GetValueOrDefault("idem"),
        OccurrenceKey = h.GetValueOrDefault("occ"),
        RecurringJobName = h.GetValueOrDefault("rec"),
        ConcurrencyKey = h.GetValueOrDefault("ckey"),
        Tenant = h.GetValueOrDefault("tenant"),
        RequiredRoles = JsonSerializer.Deserialize<string[]>(h["roles"])!,
        Result = h.GetValueOrDefault("result"),
        ErrorCode = h.GetValueOrDefault("err"),
        Progress = h.TryGetValue("progress", out var progress) ? int.Parse(progress, CultureInfo.InvariantCulture) : null,
        Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(h["meta"])!,
        Tags = h.TryGetValue("tags", out var tags) && tags != "{}" ? JsonSerializer.Deserialize<Dictionary<string, string>>(tags)! : [with(StringComparer.Ordinal)],
    };

    private static JobAttempt ToAttempt(JobId jobId, Dictionary<string, string> h) => new()
    {
        JobId = jobId,
        Number = Int(h, "number"),
        NodeId = h.GetValueOrDefault("node"),
        StartedAt = Time(h["started"]),
        FinishedAt = Time(h, "finished"),
        Outcome = h.TryGetValue("outcome", out var outcome) ? (AttemptOutcome)int.Parse(outcome, CultureInfo.InvariantCulture) : null,
        CountsTowardRetries = h["counts"] == "1",
        ExceptionType = h.GetValueOrDefault("extype"),
        ExceptionMessage = h.GetValueOrDefault("exmsg"),
        ExceptionDetails = h.GetValueOrDefault("exdet"),
        ErrorCode = h.GetValueOrDefault("err"),
        Metadata = h.TryGetValue("meta", out var meta) && meta != "{}" ? JsonSerializer.Deserialize<Dictionary<string, string>>(meta)! : [with(StringComparer.Ordinal)],
    };

    /// <summary>A recurring job from its hash; a 0.1 hash (no schedule) is read from its legacy fields, as the 0.2 upgrade describes.</summary>
    private static RecurringJob ToRecurring(Dictionary<string, string> h)
    {
        var legacy = !h.ContainsKey("sched");
        var codeCron = h.GetValueOrDefault("codeCron");
        return new RecurringJob
        {
            Name = h["name"],
            JobName = h.GetValueOrDefault("job") ?? h["name"],
            Schedule = legacy ? new RecurringSchedule { Cron = h["cron"], TimeZone = h.GetValueOrDefault("tz") } : Engine.ScheduleMath.FromJson(h["sched"]),
            Payload = h.GetValueOrDefault("payload"),
            Source = legacy ? codeCron is null ? RecurringJobSource.Runtime : RecurringJobSource.Code : (RecurringJobSource)Int(h, "src"),
            SeedFingerprint = legacy ? Engine.ScheduleMath.LegacyFingerprint(codeCron, h.GetValueOrDefault("codeTz")) : h.GetValueOrDefault("fp"),
            IsPaused = h.GetValueOrDefault("paused") == "1",
            PauseReason = h.GetValueOrDefault("reason"),
            PausedBy = h.GetValueOrDefault("pausedBy"),
            PausedAt = Time(h, "pausedAt"),
            CreatedAt = Time(h["created"]),
            LastOccurrence = Time(h, "last"),
            NextDueAt = Time(h, "next"),
            PendingOccurrence = Time(h, "pocc"),
            PendingSince = Time(h, "psince"),
            OccurrenceCount = h.TryGetValue("count", out var count) ? int.Parse(count, CultureInfo.InvariantCulture) : 0,
            Revision = h.TryGetValue("rev", out var revision) ? long.Parse(revision, CultureInfo.InvariantCulture) : 1,
            UpdatedAt = Time(h["updated"]),
            UpdatedBy = h.GetValueOrDefault("by"),
        };
    }

    private static readonly DateTimeOffset ScoreEpoch = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The score of the creation-ordered indexes (<c>jobs</c>, <c>jobs:name:*</c>, <c>state:*</c>): ticks since 2020-01-01 UTC. A sorted-set score
    /// is a double, exact up to 2^53: raw ticks (about 6.4e17) would round to 128 ticks and break the <see cref="IJobStorage.QueryJobsAsync"/> order.
    /// </summary>
    // ponytail: exact for creation times within about 28 years of 2020 (until 2048); past that, order by a lexicographic member instead.
    private static string CreatedScore(DateTimeOffset createdAt)
        => (createdAt.UtcTicks - ScoreEpoch.UtcTicks).ToString(CultureInfo.InvariantCulture);

    public async Task<IReadOnlyList<JobLease>> AcquireBatchAsync(AcquireRequest request, int maxJobs, CancellationToken cancellationToken)
    {
        var args = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["node"] = request.NodeId,
            ["roles"] = request.Roles,
            ["queues"] = request.Queues,
            ["names"] = request.JobNames,
            ["limits"] = request.Limits.ToDictionary(l => l.Key, l => new { max = l.Value.MaxConcurrency, perKey = l.Value.MaxPerKey }, StringComparer.Ordinal),
            ["now"] = Ticks(request.Now),
            ["max"] = maxJobs,
        };
        var result = (RedisResult[])(await EvalAsync(RedisScripts.Acquire, [Json(args)]))!;
        return [.. result.Select(hash => ToJob(ToDictionary((RedisResult[])hash!))).Select(job => new JobLease(job, request.NodeId, job.Attempt))];
    }

    /// <summary>
    /// The 0.1 upgrade shim (remove in 0.3): puts the waiting jobs 0.1 wrote into their recurring job's <c>recwait</c> set, so a later
    /// CancelPrevious insert cancels them. Idempotent; ZSCAN over the scheduled and enqueued indexes and one short script per batch, so Redis
    /// is never blocked for long. Run at every start, so the last node of a rolling upgrade also catches what the 0.1 nodes wrote meanwhile.
    /// </summary>
    private async Task IndexWaitingJobsAsync(CancellationToken cancellationToken)
    {
        const int batchSize = 500;
        foreach (var state in (JobState[])[JobState.Scheduled, JobState.Enqueued])
        {
            var batch = new List<RedisValue>(batchSize);
            await foreach (var entry in Redis.SortedSetScanAsync(StateKey(state), pageSize: batchSize).WithCancellation(cancellationToken))
            {
                batch.Add(entry.Element);
                if (batch.Count == batchSize)
                {
                    await EvalAsync(RedisScripts.IndexWaiting, [.. batch]);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await EvalAsync(RedisScripts.IndexWaiting, [.. batch]);
            }
        }
    }

    public async Task<IReadOnlyList<JobEvent>> ReadChangesAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken)
    {
        // The scripts index each change by its time in milliseconds (see RedisScripts.changed): the first `take` entries name the jobs to load.
        // An entry can name no change (the end of a released or throttled attempt, a deleted job), so the page is read again with twice the
        // entries until it holds `limit` changes or the index has no more: a short page means no more changes.
        for (var take = limit; ; take *= 2)
        {
            var entries = await Redis.SortedSetRangeByScoreWithScoresAsync(P + "changes", since.UtcTicks / TimeSpan.TicksPerMillisecond, double.PositiveInfinity, take: take);
            var ids = entries.Select(e => (string)e.Element!).Select(m => m[..m.IndexOf(':', StringComparison.Ordinal)]).Distinct(StringComparer.Ordinal).ToList();
            var batch = Redis.CreateBatch();
            var reads = ids.Select(id => batch.HashGetAllAsync(P + "job:" + id)).ToList();
            batch.Execute();
            List<JobExecution> jobs = [.. (await Task.WhenAll(reads)).Where(h => h.Length > 0).Select(h => ToJob(ToDictionary(h)))];
            batch = Redis.CreateBatch();
            var attemptReads = jobs.Select(j => Enumerable.Range(1, j.Attempt).Select(n => batch.HashGetAllAsync($"{P}attempt:{Key(j.Id)}:{n}")).ToList()).ToList();
            batch.Execute();
            var changes = new List<JobEvent>();
            for (var i = 0; i < jobs.Count; i++)
            {
                var attempts = await Task.WhenAll(attemptReads[i]);
                changes.AddRange(JobChanges.Of(jobs[i], [.. attempts.Where(h => h.Length > 0).Select(h => ToAttempt(jobs[i].Id, ToDictionary(h)))], since));
            }

            if (entries.Length < take)
            {
                return JobChanges.Page(changes, limit);
            }

            // A full read can leave out jobs whose changes come before the later changes of the jobs it loaded: keep only the changes up to
            // its last entry's millisecond.
            var last = (long)entries[^1].Score;
            changes.RemoveAll(c => c.At.UtcTicks / TimeSpan.TicksPerMillisecond > last);
            if (changes.Count >= limit)
            {
                return JobChanges.Page(changes, limit);
            }
        }
    }
}
