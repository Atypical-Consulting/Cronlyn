using System.Globalization;

namespace Cronlyn.Storage;

/// <summary>In-memory storage for tests and single-process tools. Everything is lost on restart.</summary>
/// <remarks>
/// The reference implementation of <see cref="IJobStorage"/>: every method runs under one lock, which makes each of them atomic, so
/// several in-process nodes sharing one instance get the same guarantees as nodes sharing a database. Other providers mirror its semantics.
/// </remarks>
internal sealed class InMemoryJobStorage : IJobStorage
{
    // ponytail: one global lock and linear scans; fine for tests and single-process tools, not for large backlogs.
    private readonly Lock _lock = new();
    private readonly Dictionary<JobId, StoredJob> _jobs = [];
    private readonly Dictionary<JobId, List<JobAttempt>> _attempts = [];
    private readonly Dictionary<JobId, List<ExecutionLogEntry>> _logs = [];
    private readonly Dictionary<string, NodeInfo> _nodes = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, RecurringJob> _recurring = [with(StringComparer.Ordinal)];
    private readonly List<AuditEntry> _audit = [];
    private readonly Dictionary<(string Scope, string Key), (string Value, DateTimeOffset? ExpiresAt)> _values = [];
    private readonly Dictionary<string, (long Value, DateTimeOffset ExpiresAt)> _counters = [with(StringComparer.Ordinal)];
    private readonly SortedDictionary<long, ApprovalRequest> _approvals = [];
    private readonly Dictionary<(string JobName, string Key), JobId> _idempotencyHolders = [];
    private long _sequence;

    // Tenant turns per (queue, tenant), "" for the jobs without a tenant: the claim that served each last. A queue is listed once it held a tenant job.
    private readonly Dictionary<(string Queue, string Tenant), long> _turns = [];
    private long _turn;

    private static readonly JobState[] FinalStates = [JobState.Succeeded, JobState.Skipped, JobState.Expired, JobState.Cancelled, JobState.DeadLettered];

    /// <inheritdoc />
    public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // ---------------------------------------------------------------- jobs

    /// <inheritdoc />
    public Task<EnqueueResult> EnqueueAsync(NewJob job, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(Insert(job));
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<EnqueueResult>> EnqueueBatchAsync(IReadOnlyList<NewJob> jobs, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var ids = new HashSet<JobId>();
            if (jobs.FirstOrDefault(j => !ids.Add(j.Id) || _jobs.ContainsKey(j.Id)) is { } duplicate)
            {
                throw new InvalidOperationException($"Job {duplicate.Id} already exists or appears twice in the batch; nothing was stored.");
            }

            return Task.FromResult<IReadOnlyList<EnqueueResult>>([.. jobs.Select(Insert)]);
        }
    }

    /// <inheritdoc />
    public Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_jobs.GetValueOrDefault(jobId)?.Job);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<JobExecution>> GetJobsAsync(IReadOnlyCollection<JobId> jobIds, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<JobExecution>>([.. jobIds.Distinct().Select(id => _jobs.GetValueOrDefault(id)?.Job).OfType<JobExecution>()]);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<JobAttempt>> GetAttemptsAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<JobAttempt>>(_attempts.TryGetValue(jobId, out var list) ? [.. list] : []);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<JobEvent>> ReadChangesAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken = default)
    {
        // ponytail: scans every job each call; fine for development and tests, which is what this storage is for.
        lock (_lock)
        {
            return Task.FromResult(JobChanges.Page(_jobs.Values.SelectMany(s => JobChanges.Of(s.Job, _attempts.GetValueOrDefault(s.Job.Id) ?? [], since)), limit));
        }
    }

    /// <inheritdoc />
    public Task<Page<JobExecution>> QueryJobsAsync(JobQuery query, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            // The IJobStorage order: CreatedAt, then the id's "N" string, both descending unless OldestFirst. The cursor is the last item's (CreatedAt, id).
            var sign = query.OldestFirst ? 1 : -1;
            IEnumerable<(JobExecution Job, string Id)> ordered = Filter(query)
                .Select(j => (j.Job, Id: j.Job.Id.ToString()))
                .Order(Comparer<(JobExecution Job, string Id)>.Create((a, b) => sign * Compare(a.Job.CreatedAt.UtcTicks, a.Id, b.Job.CreatedAt.UtcTicks, b.Id)));
            if (query.Cursor is { } cursor)
            {
                var separator = cursor.IndexOf('_', StringComparison.Ordinal);
                var ticks = long.Parse(cursor.AsSpan(0, separator), CultureInfo.InvariantCulture);
                var id = cursor[(separator + 1)..];
                ordered = ordered.Where(j => sign * Compare(j.Job.CreatedAt.UtcTicks, j.Id, ticks, id) > 0);
            }

            var page = ordered.Take(query.Limit + 1).ToList();
            var next = page.Count > query.Limit
                ? string.Create(CultureInfo.InvariantCulture, $"{page[query.Limit - 1].Job.CreatedAt.UtcTicks}_{page[query.Limit - 1].Id}")
                : null;
            return Task.FromResult(new Page<JobExecution>([.. page.Take(query.Limit).Select(j => j.Job)], next));
        }

        static int Compare(long ticksA, string idA, long ticksB, string idB)
            => ticksA != ticksB ? ticksA.CompareTo(ticksB) : string.CompareOrdinal(idA, idB);
    }

    /// <inheritdoc />
    public Task<long> CountJobsAsync(JobQuery query, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult((long)Filter(query).Count());
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<QueueBacklog>> GetBacklogAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<QueueBacklog>>([.. _jobs.Values
                .Where(s => s.Job.State == JobState.Enqueued)
                .GroupBy(s => (s.Job.JobName, s.Job.Queue))
                .Select(g => new QueueBacklog(g.Key.JobName, g.Key.Queue, g.Count(), g.Min(s => s.Job.DueAt)))]);
        }
    }

    /// <inheritdoc />
    public Task<bool> DeleteJobAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(Delete(jobId));
        }
    }

    /// <inheritdoc />
    public Task<int> PromoteDueJobsAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var due = _jobs.Values.Where(s => s.Job.State == JobState.Scheduled && s.Job.DueAt <= now).ToList();
            foreach (var stored in due)
            {
                stored.Job = stored.Job with { State = JobState.Enqueued };
            }

            return Task.FromResult(due.Count);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<JobId>> ExpireJobsAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var expired = _jobs.Values
                .Where(s => s.Job.State is JobState.Scheduled or JobState.Enqueued && s.Job.ExpiresAt <= now)
                .ToList();
            foreach (var stored in expired)
            {
                stored.Job = stored.Job with { State = JobState.Expired, FinishedAt = now };
            }

            return Task.FromResult<IReadOnlyList<JobId>>([.. expired.Select(s => s.Job.Id)]);
        }
    }

    // ---------------------------------------------------------------- leasing

    /// <inheritdoc />
    public Task<JobLease?> TryAcquireAsync(AcquireRequest request, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var now = request.Now;
            var running = _jobs.Values.Where(s => s.Job.State == JobState.Running).Select(s => s.Job).ToList();
            var candidates = _jobs.Values
                .Select(s => s.Job)
                .Where(j => j.State == JobState.Enqueued || (j.State == JobState.Scheduled && j.DueAt <= now))
                .Where(j => !(j.ExpiresAt <= now))
                .Where(j => request.JobNames.Contains(j.JobName, StringComparer.Ordinal) && j.RequiredRoles.All(request.Roles.Contains))
                .Where(j => IndexOf(request.Queues, j.Queue) >= 0)
                .Where(j => WithinLimits(j, running, request.Limits))
                // No lambda here may capture j: the closure would be allocated for every candidate, not only for overlap-policy ones.
                .Where(j => _jobs[j.Id].Overlap is not (OverlapPolicy.BufferOne or OverlapPolicy.CancelPrevious)
                    || !running.Select(r => r.RecurringJobName).Contains(j.RecurringJobName, StringComparer.Ordinal))
                .ToList();
            if (candidates.Count == 0)
            {
                return Task.FromResult<JobLease?>(null);
            }

            // The first candidate by queue priority, due time and insertion order: one pass, so that claiming 10,000 jobs is not 10,000 sorts.
            var candidate = candidates.MinBy(j => (IndexOf(request.Queues, j.Queue), j.DueAt, _jobs[j.Id].Sequence))!;
            var queue = candidate.Queue;

            // Tenants: in the queue of the first candidate, the first candidate of the tenant claimed least recently.
            if (_turns.ContainsKey((queue, "")))
            {
                candidate = candidates.Where(j => j.Queue == queue).OrderBy(j => j.DueAt).ThenBy(j => _jobs[j.Id].Sequence)
                    .GroupBy(j => j.Tenant ?? "", StringComparer.Ordinal).Select(g => g.First())
                    .OrderBy(j => _turns[(queue, j.Tenant ?? "")]).ThenBy(j => j.Tenant ?? "", StringComparer.Ordinal).First();
                _turns[(queue, candidate.Tenant ?? "")] = ++_turn;
            }

            var attempt = candidate.Attempt + 1;
            var claimed = candidate with
            {
                State = JobState.Running,
                NodeId = request.NodeId,
                StartedAt = now,
                FinishedAt = null,
                Attempt = attempt,
                Progress = null,
            };
            _jobs[claimed.Id].Job = claimed;
            AttemptsOf(claimed.Id).Add(new JobAttempt { JobId = claimed.Id, Number = attempt, NodeId = request.NodeId, StartedAt = now });
            return Task.FromResult<JobLease?>(new JobLease(claimed, request.NodeId, attempt));
        }
    }

    /// <inheritdoc />
    public Task<bool> CompleteAttemptAsync(JobLease lease, AttemptCompletion completion, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_jobs.TryGetValue(lease.Job.Id, out var stored)
                || stored.Job.State != JobState.Running
                || stored.Job.NodeId != lease.NodeId
                || stored.Job.Attempt != lease.Attempt)
            {
                return Task.FromResult(false);
            }

            FinishAttempt(lease.Job.Id, lease.Attempt, completion);
            var final = FinalStates.Contains(completion.NewState);

            // A cancellation request outlives a release or a retry (as in the EF Core and Redis providers): the next attempt is cancelled.
            stored.Job = stored.Job with
            {
                State = completion.NewState,
                DueAt = completion.NextDueAt ?? stored.Job.DueAt,
                FinishedAt = final ? completion.FinishedAt : null,
                Result = completion.Result ?? stored.Job.Result,
                ErrorCode = completion.ErrorCode,
            };

            foreach (var followUp in completion.FollowUpJobs)
            {
                Insert(followUp);
            }

            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<CancelResult> RequestCancellationAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_jobs.TryGetValue(jobId, out var stored))
            {
                return Task.FromResult(CancelResult.NotFound);
            }

            switch (stored.Job.State)
            {
                case JobState.Scheduled or JobState.Enqueued:
                    stored.Job = stored.Job with { State = JobState.Cancelled, FinishedAt = now };
                    return Task.FromResult(CancelResult.Cancelled);
                case JobState.Running:
                    stored.Job = stored.Job with { CancelRequested = true };
                    return Task.FromResult(CancelResult.Requested);
                default:
                    return Task.FromResult(CancelResult.AlreadyFinished);
            }
        }
    }

    /// <inheritdoc />
    public Task<bool> ReplayAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_jobs.TryGetValue(jobId, out var stored) || stored.Job.State is not (JobState.DeadLettered or JobState.Cancelled or JobState.Expired or JobState.Skipped))
            {
                return Task.FromResult(false);
            }

            stored.Job = stored.Job with
            {
                State = JobState.Enqueued,
                DueAt = now,
                FinishedAt = null,
                RetryBudgetStart = stored.Job.Attempt,
                ErrorCode = null,
                CancelRequested = false,
                ExpiresAt = null,
            };
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<bool> UpdatePendingJobAsync(
        JobId jobId, DateTimeOffset? dueAt, string? payload, int payloadVersion, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_jobs.TryGetValue(jobId, out var stored) || stored.Job.State is not (JobState.Scheduled or JobState.Enqueued))
            {
                return Task.FromResult(false);
            }

            var job = stored.Job;
            if (dueAt is { } due)
            {
                job = job with { DueAt = due > now ? due : now, State = due > now ? JobState.Scheduled : JobState.Enqueued };
            }

            stored.Job = payload is null ? job : job with { Payload = payload, PayloadVersion = payloadVersion };
            return Task.FromResult(true);
        }
    }

    // ---------------------------------------------------------------- nodes

    /// <inheritdoc />
    public Task<IReadOnlyList<JobId>> HeartbeatAsync(NodeInfo node, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var existing = _nodes.GetValueOrDefault(node.NodeId);
            _nodes[node.NodeId] = node with
            {
                Status = NodeStatus.Active,
                StartedAt = existing is { Status: NodeStatus.Active } ? existing.StartedAt : node.StartedAt,
                LastHeartbeatAt = now,
            };

            return Task.FromResult<IReadOnlyList<JobId>>([.. _jobs.Values
                .Select(s => s.Job)
                .Where(j => j.State == JobState.Running && j.NodeId == node.NodeId && j.CancelRequested)
                .Select(j => j.Id)]);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTimeOffset>> GetHeartbeatsAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyDictionary<string, DateTimeOffset>>(
                _nodes.Values.Where(n => n.Status == NodeStatus.Active).ToDictionary(n => n.NodeId, n => n.LastHeartbeatAt, StringComparer.Ordinal));
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<JobId>> MarkDeadNodesAsync(IReadOnlyDictionary<string, DateTimeOffset> silent, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var released = new List<JobId>();
            foreach (var node in _nodes.Values.Where(n => n.Status == NodeStatus.Active && silent.TryGetValue(n.NodeId, out var last) && n.LastHeartbeatAt == last).ToList())
            {
                _nodes[node.NodeId] = node with { Status = NodeStatus.Dead };
                foreach (var stored in _jobs.Values.Where(s => s.Job.State == JobState.Running && s.Job.NodeId == node.NodeId))
                {
                    FinishAttempt(stored.Job.Id, stored.Job.Attempt, new AttemptCompletion
                    {
                        Outcome = AttemptOutcome.Released,
                        NewState = JobState.Enqueued,
                        FinishedAt = now,
                        CountsTowardRetries = false,
                    });
                    stored.Job = stored.Job with { State = JobState.Enqueued, DueAt = now };
                    released.Add(stored.Job.Id);
                }
            }

            return Task.FromResult<IReadOnlyList<JobId>>(released);
        }
    }

    /// <inheritdoc />
    public Task StopNodeAsync(string nodeId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_nodes.TryGetValue(nodeId, out var node))
            {
                _nodes[nodeId] = node with { Status = NodeStatus.Stopped };
            }

            return Task.CompletedTask;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<NodeInfo>>([.. _nodes.Values]);
        }
    }

    // ---------------------------------------------------------------- recurring jobs

    /// <inheritdoc />
    public Task<RecurringJob?> GetRecurringJobAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_recurring.GetValueOrDefault(name));
        }
    }

    /// <inheritdoc />
    public Task<Page<RecurringJob>> QueryRecurringJobsAsync(string? jobName, string? cursor, int limit, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            // The cursor is the last name returned: names are unique and ordered, so an insert never shifts the next page.
            var page = _recurring.Values
                .Where(r => jobName is null || r.JobName == jobName)
                .Where(r => cursor is null || string.CompareOrdinal(r.Name, cursor) > 0)
                .OrderBy(r => r.Name, StringComparer.Ordinal)
                .Take(limit + 1)
                .ToList();
            return Task.FromResult(new Page<RecurringJob>([.. page.Take(limit)], page.Count > limit ? page[limit - 1].Name : null));
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RecurringJob>> GetDueRecurringJobsAsync(
        DateTimeOffset now, DateTimeOffset staleBefore, IReadOnlyCollection<string> jobNames, int limit, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<RecurringJob>>([.. _recurring.Values
                .Where(r => jobNames.Contains(r.JobName, StringComparer.Ordinal))
                .Select(r => (Job: r, At: DueAt(r)))
                .Where(r => r.At is not null)
                .OrderBy(r => r.At).ThenBy(r => r.Job.Name, StringComparer.Ordinal)
                .Take(limit)
                .Select(r => r.Job)]);
        }

        DateTimeOffset? DueAt(RecurringJob r)
        {
            var due = !r.IsPaused && r.NextDueAt <= now ? r.NextDueAt : null;
            var stale = r.PendingSince <= staleBefore ? r.PendingSince : null;
            return due is null ? stale : stale is null || due < stale ? due : stale;
        }
    }

    /// <inheritdoc />
    public Task<bool> SaveRecurringJobAsync(RecurringJobWrite write, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var exists = _recurring.TryGetValue(write.Job.Name, out var stored);
            if (write.ExpectedRevision == 0
                ? exists
                : !exists || stored!.Revision != write.ExpectedRevision || stored.LastOccurrence != write.ExpectedLastOccurrence)
            {
                return Task.FromResult(false);
            }

            _recurring[write.Job.Name] = write.Job with
            {
                Revision = write.ExpectedRevision + 1,
                PendingOccurrence = stored?.PendingOccurrence,
                PendingSince = stored?.PendingSince,
            };
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<bool> TryAdvanceRecurringJobAsync(RecurringJobAdvance advance, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_recurring.TryGetValue(advance.Name, out var job)
                || job.Revision != advance.ExpectedRevision
                || job.LastOccurrence != advance.ExpectedLastOccurrence
                || job.PendingSince != advance.ExpectedPendingSince)
            {
                return Task.FromResult(false);
            }

            _recurring[advance.Name] = job with
            {
                LastOccurrence = advance.LastOccurrence,
                NextDueAt = advance.NextDueAt,
                PendingOccurrence = advance.PendingOccurrence,
                PendingSince = advance.PendingSince,
                OccurrenceCount = job.OccurrenceCount + advance.OccurrencesAdded,
            };
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<bool> RemoveRecurringJobAsync(string name, long? expectedRevision, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(
                _recurring.TryGetValue(name, out var job) && (expectedRevision is null || job.Revision == expectedRevision) && _recurring.Remove(name));
        }
    }

    // ---------------------------------------------------------------- logs, progress, audit

    /// <inheritdoc />
    public Task AppendLogsAsync(IReadOnlyList<ExecutionLogEntry> entries, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            foreach (var entry in entries.Where(e => _jobs.ContainsKey(e.JobId)))
            {
                if (!_logs.TryGetValue(entry.JobId, out var list))
                {
                    _logs[entry.JobId] = list = [];
                }

                list.Add(entry);
            }

            return Task.CompletedTask;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ExecutionLogEntry>> GetLogsAsync(JobId jobId, int? attempt, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<ExecutionLogEntry>>(_logs.TryGetValue(jobId, out var list)
                ? [.. list.Where(e => attempt is null || e.Attempt == attempt)]
                : []);
        }
    }

    /// <inheritdoc />
    public Task SetProgressAsync(JobId jobId, int percent, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var stored))
            {
                stored.Job = stored.Job with { Progress = Math.Clamp(percent, 0, 100) };
            }

            return Task.CompletedTask;
        }
    }

    /// <inheritdoc />
    public Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _audit.Add(entry);
            return Task.CompletedTask;
        }
    }

    /// <inheritdoc />
    public Task<Page<AuditEntry>> QueryAuditAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            // Index from the end: newest first, and the cursor (the index of the last item returned) stays valid as entries are appended.
            var start = query.Cursor is { } cursor ? int.Parse(cursor, CultureInfo.InvariantCulture) - 1 : _audit.Count - 1;
            var items = new List<AuditEntry>();
            var index = start;
            for (; index >= 0 && items.Count < query.Limit; index--)
            {
                if (Matches(_audit[index], query))
                {
                    items.Add(_audit[index]);
                }
            }

            var hasMore = Enumerable.Range(0, index + 1).Any(i => Matches(_audit[i], query));
            return Task.FromResult(new Page<AuditEntry>(items, hasMore ? (index + 1).ToString(CultureInfo.InvariantCulture) : null));
        }

        static bool Matches(AuditEntry entry, AuditQuery query)
            => (query.Target is null || entry.Target == query.Target)
               && (query.Actor is null || entry.Actor == query.Actor)
               && (query.Source is null || entry.Source == query.Source)
               && (query.Action is null || entry.Action == query.Action)
               && (query.AtOrAfter is null || entry.Timestamp >= query.AtOrAfter)
               && (query.Before is null || entry.Timestamp < query.Before);
    }

    // ---------------------------------------------------------------- approvals

    /// <inheritdoc />
    public Task SaveApprovalAsync(ApprovalRequest approval, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _approvals[approval.Id] = approval;
            return Task.CompletedTask;
        }
    }

    /// <inheritdoc />
    public Task<ApprovalRequest?> GetApprovalAsync(long id, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_approvals.GetValueOrDefault(id));
        }
    }

    /// <inheritdoc />
    public Task<Page<ApprovalRequest>> QueryApprovalsAsync(ApprovalQuery query, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var before = query.Cursor is { } cursor ? long.Parse(cursor, CultureInfo.InvariantCulture) : long.MaxValue;
            var limit = Math.Max(1, query.Limit);
            var page = _approvals.Values.Reverse().Where(a => a.Id < before && (query.State is null || a.State == query.State)).Take(limit + 1).ToList();
            var next = page.Count > limit ? page[limit - 1].Id.ToString(CultureInfo.InvariantCulture) : null;
            return Task.FromResult(new Page<ApprovalRequest>([.. page.Take(limit)], next));
        }
    }

    // ---------------------------------------------------------------- key-value and counters

    /// <inheritdoc />
    public Task<string?> GetValueAsync(string scope, string key, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_values.TryGetValue((scope, key), out var value) ? value.Value : null);
        }
    }

    /// <inheritdoc />
    public Task SetValueAsync(string scope, string key, string value, DateTimeOffset? expiresAt, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _values[(scope, key)] = (value, expiresAt);
            return Task.CompletedTask;
        }
    }

    /// <inheritdoc />
    public Task<long> IncrementCounterAsync(string key, long delta, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_counters.TryGetValue(key, out var counter) && delta == 0)
            {
                return Task.FromResult(0L);
            }

            var value = counter.Value + delta;
            _counters[key] = (value, expiresAt);
            return Task.FromResult(value);
        }
    }

    // ---------------------------------------------------------------- retention

    /// <inheritdoc />
    public Task<int> PurgeFinishedJobsAsync(DateTimeOffset finishedBefore, IReadOnlyCollection<JobState> states, IReadOnlyCollection<string>? onlyJobNames, IReadOnlyCollection<string>? exceptJobNames, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var purged = _jobs.Values
                .Where(s => states.Contains(s.Job.State) && s.Job.FinishedAt < finishedBefore
                    && (onlyJobNames is null || onlyJobNames.Contains(s.Job.JobName, StringComparer.Ordinal)) && !(exceptJobNames?.Contains(s.Job.JobName, StringComparer.Ordinal) ?? false))
                .Select(s => s.Job.Id)
                .ToList();
            purged.ForEach(id => Delete(id));

            if (onlyJobNames is not null)
            {
                return Task.FromResult(purged.Count);
            }

            // The provider never reads the clock, so expired values and counters are dropped here, once they are older than the retention period.
            foreach (var key in _values.Where(v => v.Value.ExpiresAt < finishedBefore).Select(v => v.Key).ToList())
            {
                _values.Remove(key);
            }

            foreach (var key in _counters.Where(c => c.Value.ExpiresAt < finishedBefore).Select(c => c.Key).ToList())
            {
                _counters.Remove(key);
            }

            return Task.FromResult(purged.Count);
        }
    }

    // ---------------------------------------------------------------- helpers (called under the lock)

    private EnqueueResult Insert(NewJob job)
    {
        // The occurrence key first: it is unique forever, so a job that also carries an idempotency key never gets a second execution of its occurrence.
        ClearPendingMarker(job);
        if (job.OccurrenceKey is { } occurrence)
        {
            var duplicate = _jobs.Values.Select(s => s.Job).FirstOrDefault(j => j.OccurrenceKey == occurrence);
            if (duplicate is not null)
            {
                return new EnqueueResult(duplicate.Id, false);
            }
        }

        // The key is held by the last job inserted with it, which deduplicates while it was created within the window.
        if (job.IdempotencyKey is { } key)
        {
            if (_idempotencyHolders.TryGetValue((job.JobName, key), out var holderId)
                && _jobs.TryGetValue(holderId, out var holder)
                && !(holder.Job.CreatedAt < job.IdempotencyWindowStart))
            {
                if (!job.Debounce)
                {
                    return new EnqueueResult(holderId, false);
                }

                if (holder.Job.State is JobState.Scheduled or JobState.Enqueued)
                {
                    holder.Job = holder.Job with
                    {
                        Payload = job.Payload,
                        PayloadVersion = job.PayloadVersion,
                        DueAt = job.DueAt,
                        State = job.State,
                        ExpiresAt = job.ExpiresAt,
                        ConcurrencyKey = job.ConcurrencyKey,
                        Tags = job.Tags,
                    };
                    return new EnqueueResult(holderId, false);
                }
            }

            _idempotencyHolders[(job.JobName, key)] = job.Id;
        }

        if (job.Tenant is { } tenant)
        {
            _turns.TryAdd((job.Queue, tenant), 0);
            _turns.TryAdd((job.Queue, ""), 0);
        }

        var (skipped, cancelled) = job.State != JobState.Skipped ? Overlaps(job) : (false, 0);
        _jobs[job.Id] = new StoredJob(++_sequence, job.Overlap, new JobExecution
        {
            Id = job.Id,
            JobName = job.JobName,
            State = skipped ? JobState.Skipped : job.State,
            Queue = job.Queue,
            Payload = job.Payload,
            PayloadVersion = job.PayloadVersion,
            CreatedAt = job.CreatedAt,
            DueAt = job.DueAt,
            ExpiresAt = job.ExpiresAt,
            FinishedAt = skipped || job.State == JobState.Skipped ? job.CreatedAt : null,
            IdempotencyKey = job.IdempotencyKey,
            OccurrenceKey = job.OccurrenceKey,
            RecurringJobName = job.RecurringJobName,
            ConcurrencyKey = job.ConcurrencyKey,
            Tenant = job.Tenant,
            RequiredRoles = job.RequiredRoles,
            Metadata = job.Metadata,
            Tags = job.Tags,
        });
        return new EnqueueResult(job.Id, true, cancelled);
    }

    /// <summary>
    /// Applies the job's overlap policy to the other jobs of its recurring job: whether the job is to be inserted Skipped, and how many waiting
    /// jobs it cancelled.
    /// </summary>
    private (bool Skipped, int Cancelled) Overlaps(NewJob job)
    {
        if (job.RecurringJobName is not { } name || job.Overlap is null or OverlapPolicy.Allow)
        {
            return (false, 0);
        }

        var others = _jobs.Values.Where(s => s.Job.RecurringJobName == name).ToList();
        var running = others.Any(s => s.Job.State == JobState.Running);
        switch (job.Overlap)
        {
            case OverlapPolicy.Skip:
                return (running, 0);
            case OverlapPolicy.BufferOne:
                return (running && others.Any(s => s.Overlap == OverlapPolicy.BufferOne && s.Job.State is JobState.Scheduled or JobState.Enqueued), 0);
            default: // CancelPrevious
                var cancelled = 0;
                foreach (var other in others)
                {
                    if (other.Job.State is JobState.Scheduled or JobState.Enqueued)
                    {
                        other.Job = other.Job with { State = JobState.Cancelled, FinishedAt = job.CreatedAt };
                        cancelled++;
                    }
                    else if (other.Job.State == JobState.Running)
                    {
                        other.Job = other.Job with { CancelRequested = true };
                    }
                }

                return (false, cancelled);
        }
    }

    /// <summary>Clears the pending marker of <see cref="NewJob.PendingOccurrenceOf"/> when it names the job's occurrence.</summary>
    private void ClearPendingMarker(NewJob job)
    {
        if (job.PendingOccurrenceOf is { } name
            && _recurring.TryGetValue(name, out var recurring)
            && recurring.PendingOccurrence is { } pending
            && Engine.ScheduleMath.OccurrenceKey(name, pending) == job.OccurrenceKey)
        {
            _recurring[name] = recurring with { PendingOccurrence = null, PendingSince = null };
        }
    }

    private bool Delete(JobId jobId)
    {
        _attempts.Remove(jobId);
        _logs.Remove(jobId);
        var scope = $"job:{jobId}";
        foreach (var key in _values.Keys.Where(k => k.Scope == scope).ToList())
        {
            _values.Remove(key);
        }

        if (_jobs.TryGetValue(jobId, out var stored) && stored.Job.IdempotencyKey is { } idempotencyKey
            && _idempotencyHolders.TryGetValue((stored.Job.JobName, idempotencyKey), out var holder) && holder == jobId)
        {
            _idempotencyHolders.Remove((stored.Job.JobName, idempotencyKey));
        }

        return _jobs.Remove(jobId);
    }

    private IEnumerable<StoredJob> Filter(JobQuery query) => _jobs.Values.Where(s =>
        (query.JobName is null || s.Job.JobName == query.JobName)
        && (query.States is null || query.States.Contains(s.Job.State))
        && (query.Queue is null || s.Job.Queue == query.Queue)
        && (query.RecurringJobName is null || s.Job.RecurringJobName == query.RecurringJobName)
        && (query.NodeId is null || s.Job.NodeId == query.NodeId)
        && (query.DueAtOrBefore is null || s.Job.DueAt <= query.DueAtOrBefore)
        && (query.CreatedAtOrAfter is null || s.Job.CreatedAt >= query.CreatedAtOrAfter)
        && (query.CreatedBefore is null || s.Job.CreatedAt < query.CreatedBefore)
        && (query.Tags is null || query.Tags.All(t => s.Job.Tags.TryGetValue(t.Key, out var value) && value == t.Value)));

    private List<JobAttempt> AttemptsOf(JobId jobId)
    {
        if (!_attempts.TryGetValue(jobId, out var list))
        {
            _attempts[jobId] = list = [];
        }

        return list;
    }

    private void FinishAttempt(JobId jobId, int number, AttemptCompletion completion)
    {
        var list = AttemptsOf(jobId);
        var index = list.FindIndex(a => a.Number == number);
        if (index < 0)
        {
            return;
        }

        var attempt = list[index];
        var metadata = new Dictionary<string, string>(attempt.Metadata, StringComparer.Ordinal);
        foreach (var (key, value) in JobChanges.MetadataOf(completion) ?? new Dictionary<string, string>(StringComparer.Ordinal))
        {
            metadata[key] = value;
        }

        list[index] = attempt with
        {
            FinishedAt = completion.FinishedAt,
            Outcome = completion.Outcome,
            CountsTowardRetries = completion.CountsTowardRetries,
            ExceptionType = completion.ExceptionType,
            ExceptionMessage = completion.ExceptionMessage,
            ExceptionDetails = completion.ExceptionDetails,
            ErrorCode = completion.ErrorCode,
            Metadata = metadata,
        };
    }

    private static bool WithinLimits(JobExecution job, List<JobExecution> running, IReadOnlyDictionary<string, ConcurrencyLimit> limits)
    {
        if (!limits.TryGetValue(job.JobName, out var limit))
        {
            return true;
        }

        var sameName = running.Where(r => r.JobName == job.JobName).ToList();
        return !(sameName.Count >= limit.MaxConcurrency)
            && !(job.ConcurrencyKey is not null && sameName.Count(r => r.ConcurrencyKey == job.ConcurrencyKey) >= limit.MaxPerKey);
    }

    private static int IndexOf(IReadOnlyList<string> queues, string queue)
    {
        for (var i = 0; i < queues.Count; i++)
        {
            if (queues[i] == queue)
            {
                return i;
            }
        }

        return -1;
    }

    private sealed class StoredJob(long sequence, OverlapPolicy? overlap, JobExecution job)
    {
        public long Sequence { get; } = sequence;
        public OverlapPolicy? Overlap { get; } = overlap;
        public JobExecution Job { get; set; } = job;
    }
}
