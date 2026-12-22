namespace Cronlyn.Storage;

/// <summary>
/// The storage SPI that providers implement (in-memory, EF Core, Redis). Every guarantee Cronlyn gives across nodes
/// rests on the atomicity contracts below: each method marked <b>atomic</b> must behave as one indivisible operation
/// against concurrent callers on any node (a database transaction with the right isolation or row locks, a Redis Lua script, a lock).
/// </summary>
/// <remarks>
/// <para>Cronlyn resolves <see cref="IJobStorage"/> from a DI scope, so a provider may register it scoped. The EF Core provider
/// does, so that <see cref="EnqueueAsync"/> called from a request scope writes on that scope's DbContext connection and joins its
/// current transaction without calling <c>SaveChanges</c> for the application's pending changes. The engine uses its own scopes.</para>
/// <para>All timestamps are passed in by the caller (read from <see cref="TimeProvider"/>); a provider never reads the wall clock,
/// so a <c>FakeTimeProvider</c> drives every time-based rule.</para>
/// <para>The provider stores facts; the engine decides policy (retry delays, misfires, overlap, throttling).</para>
/// </remarks>
internal interface IJobStorage
{
    /// <summary>Throws when the storage is unreachable. Used by the <c>cronlyn-storage</c> health check.</summary>
    Task PingAsync(CancellationToken cancellationToken = default);

    // ---------------------------------------------------------------- jobs

    /// <summary>
    /// Inserts a job. <b>Atomic</b> with its deduplication checks, in this order:
    /// <list type="bullet">
    /// <item>When <see cref="NewJob.OccurrenceKey"/> is set and a job with the same key exists (any state, until retention deletes it), nothing is
    /// inserted and its id is returned with <c>Created = false</c>. This is what makes one recurring occurrence create exactly one execution across
    /// nodes. It is checked first: a job that carries both keys and matches an occurrence returns that execution, whatever its idempotency key.</item>
    /// <item>When <see cref="NewJob.IdempotencyKey"/> is set, the key of a <see cref="NewJob.JobName"/> is held by the last job inserted with it
    /// (deleting or purging that job frees the key). If the holder was created at or after <see cref="NewJob.IdempotencyWindowStart"/>, nothing is
    /// inserted and the holder's id is returned with <c>Created = false</c>, whatever its state; otherwise the new job is inserted and holds the
    /// key. So with windows that vary between calls, the answer is always the holder, never an older job with the same key. With
    /// <see cref="NewJob.Debounce"/>, a holder that deduplicates and has not started gets the new job's payload and due time instead (its id is
    /// returned with <c>Created = false</c>), and a holder that has started is not a match: the new job is inserted and holds the key.</item>
    /// <item>Then <see cref="NewJob.Overlap"/>, against the other jobs with the same <see cref="NewJob.RecurringJobName"/>: <c>Skip</c> inserts
    /// the job <see cref="JobState.Skipped"/> when one is <see cref="JobState.Running"/>; <c>BufferOne</c> inserts it Skipped when one is Running
    /// and another with <c>BufferOne</c> has not started; <c>CancelPrevious</c> cancels the Scheduled and Enqueued ones and requests cancellation
    /// of the Running ones, then inserts it; <c>Allow</c> or null checks nothing.</item>
    /// <item>When <see cref="NewJob.PendingOccurrenceOf"/> is set, the pending marker of that recurring job is cleared if it names this job's
    /// occurrence, in the same operation, also when the occurrence key already exists and nothing is inserted.</item>
    /// </list>
    /// Two concurrent calls with the same key never both insert.
    /// </summary>
    Task<EnqueueResult> EnqueueAsync(NewJob job, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts several jobs, each with the rules of <see cref="EnqueueAsync"/>, in order (a later job of the batch sees the earlier ones).
    /// <b>Atomic</b> as a whole: either every job is stored or none is. A job whose <see cref="NewJob.Id"/> already exists, or appears twice in
    /// the batch, fails the whole batch with <see cref="InvalidOperationException"/> before anything is stored. Returns one result per job, in
    /// order. Fan-out stores its branches with it. The default throws <see cref="NotSupportedException"/>: a provider that cannot store a batch
    /// atomically does not pretend to.
    /// </summary>
    Task<IReadOnlyList<EnqueueResult>> EnqueueBatchAsync(IReadOnlyList<NewJob> jobs, CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} cannot store a batch of jobs atomically: implement IJobStorage.EnqueueBatchAsync.");

    /// <summary>
    /// Adds the job to the caller's unit of work without storing it: the application's own save stores it with its data, or neither. Only a
    /// storage inside the application's DbContext can; the default refuses.
    /// </summary>
    void Add(NewJob job) => throw new CronlynException(
        CronlynErrorCodes.InvalidRequest,
        "This storage has no DbContext to add a job to.",
        "Store the jobs in your DbContext with UseEntityFrameworkCore<TContext>(), or enqueue the job with EnqueueAsync once your data is saved.");

    /// <summary>The job with this id, or null when it does not exist (never created, or deleted).</summary>
    Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>The jobs with these ids that exist, in any order: one round trip for a page that needs many jobs (the audit page's rules).</summary>
    Task<IReadOnlyList<JobExecution>> GetJobsAsync(IReadOnlyCollection<JobId> jobIds, CancellationToken cancellationToken = default);

    /// <summary>The attempts of a job, in order.</summary>
    Task<IReadOnlyList<JobAttempt>> GetAttemptsAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The job changes recorded at or after <paramref name="since"/>, in <see cref="JobChangeCursor"/> order, at most <paramref name="limit"/>:
    /// built from what the storage already holds with <see cref="JobChanges.Of"/> (an attempt's start and end, a job finished without an
    /// attempt). Fewer than <paramref name="limit"/> only when no change follows: a stored record that yields no change (a released attempt)
    /// does not shorten the page. The HTTP API's event stream reads it every second. The default throws <see cref="NotSupportedException"/>.
    /// </summary>
    Task<IReadOnlyList<JobEvent>> ReadChangesAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} cannot read the job changes: implement IJobStorage.ReadChangesAsync.");

    /// <summary>
    /// A page of jobs matching the query, newest first: by <see cref="JobExecution.CreatedAt"/> descending, to the tick, then, for jobs created at
    /// the same instant, by <see cref="JobExecution.Id"/> descending, comparing the ids' 32-hex-digit <c>"N"</c> strings ordinally. With
    /// <see cref="JobQuery.OldestFirst"/> the order is exactly reversed. Insertion order plays no part: every provider returns the same order.
    /// The cursor is opaque and stable under inserts: a job created after the first page never shifts the next ones.
    /// </summary>
    Task<Page<JobExecution>> QueryJobsAsync(JobQuery query, CancellationToken cancellationToken = default);

    /// <summary>Counts the jobs matching the query's filters (cursor and limit ignored).</summary>
    Task<long> CountJobsAsync(JobQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// The <see cref="JobState.Enqueued"/> jobs grouped by job name and queue, each group with its count and earliest due time; groups with no
    /// job are left out. Read-only; nodes call it every 15 seconds for the queue gauges, so it must not scan the jobs.
    /// </summary>
    Task<IReadOnlyList<QueueBacklog>> GetBacklogAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes a job with its attempts, logs and stored values (scope <c>job:{id}</c>). <b>Atomic.</b> A running job is deleted too; its node's completion then fails the fencing check.</summary>
    Task<bool> DeleteJobAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>Moves <see cref="JobState.Scheduled"/> jobs whose <see cref="JobExecution.DueAt"/> is at or before <paramref name="now"/> to <see cref="JobState.Enqueued"/>. <b>Atomic per job.</b> Returns how many moved.</summary>
    Task<int> PromoteDueJobsAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Moves <see cref="JobState.Scheduled"/> and <see cref="JobState.Enqueued"/> jobs whose <see cref="JobExecution.ExpiresAt"/> is at or before <paramref name="now"/> to <see cref="JobState.Expired"/> (with <see cref="JobExecution.FinishedAt"/> = now). <b>Atomic per job</b>: a job is either acquired or expired, never both.</summary>
    Task<IReadOnlyList<JobId>> ExpireJobsAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    // ---------------------------------------------------------------- leasing

    /// <summary>
    /// Claims the next job for a node. <b>Atomic</b>: two nodes never claim the same job, and limits hold across all nodes. The job chosen is
    /// the first, in <see cref="AcquireRequest.Queues"/> priority order then by <see cref="JobExecution.DueAt"/>, that
    /// <list type="bullet">
    /// <item>is <see cref="JobState.Enqueued"/>, or <see cref="JobState.Scheduled"/> with <c>DueAt &lt;= Now</c>, and not expired;</item>
    /// <item>has a name in <see cref="AcquireRequest.JobNames"/> and all its <see cref="JobExecution.RequiredRoles"/> in <see cref="AcquireRequest.Roles"/>;</item>
    /// <item>would not exceed <see cref="ConcurrencyLimit.MaxConcurrency"/> running jobs of its name, nor <see cref="ConcurrencyLimit.MaxPerKey"/> running jobs of its name and <see cref="JobExecution.ConcurrencyKey"/>.</item>
    /// <item>was stored with <see cref="NewJob.Overlap"/> <c>BufferOne</c> or <c>CancelPrevious</c>: only while no other job with the same
    /// <see cref="JobExecution.RecurringJobName"/> is <see cref="JobState.Running"/>, across nodes and within one batch.</item>
    /// </list>
    /// <b>Tenants.</b> Once a queue has held a job with a <see cref="NewJob.Tenant"/>, its claims go round-robin between tenants: the job is the
    /// first claimable one, in the order above, of the tenant of that queue claimed least recently (never claimed first; ties by tenant, ordinal,
    /// the jobs without a tenant counting as the tenant <c>""</c>). A queue that never held a tenant job is claimed exactly as above.
    /// The claimed job becomes <see cref="JobState.Running"/> with <c>NodeId</c>, <c>StartedAt = Now</c> and <c>Attempt + 1</c>, and a new
    /// <see cref="JobAttempt"/> row is started. Returns null when nothing is claimable, or when the only claimable jobs are held by another node's claim in progress: the caller polls again.
    /// </summary>
    Task<JobLease?> TryAcquireAsync(AcquireRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims up to <paramref name="maxJobs"/> jobs for a node, as many calls to <see cref="TryAcquireAsync"/> would, in the order they
    /// would: the same choice, limits checked as each job is added. <b>Atomic per job.</b> Returns an empty list when nothing is claimable.
    /// The engine calls it with its number of free workers. The default calls <see cref="TryAcquireAsync"/> until it returns null;
    /// providers override it to claim the whole batch in one round trip.
    /// </summary>
    async Task<IReadOnlyList<JobLease>> AcquireBatchAsync(AcquireRequest request, int maxJobs, CancellationToken cancellationToken = default)
    {
        var leases = new List<JobLease>();
        while (leases.Count < maxJobs && await TryAcquireAsync(request, cancellationToken) is { } lease)
        {
            leases.Add(lease);
        }

        return leases;
    }

    /// <summary>
    /// Ends the leased attempt. <b>Atomic</b> and <b>fenced</b>: applies only if the job is still <see cref="JobState.Running"/> on
    /// <see cref="JobLease.NodeId"/> at <see cref="JobLease.Attempt"/> (otherwise returns false and changes nothing, for example after the node was
    /// declared dead and the job released). In one transaction: finishes the attempt row, moves the job to <see cref="AttemptCompletion.NewState"/>
    /// (with <see cref="AttemptCompletion.NextDueAt"/> for a retry or a release), stores result and error code, and inserts
    /// <see cref="AttemptCompletion.FollowUpJobs"/> (chain continuations, compensations) with the same rules as <see cref="EnqueueAsync"/>.
    /// <see cref="JobExecution.NodeId"/> keeps the lease's node, whatever the new state (a retry or a release included), until the next claim.
    /// </summary>
    Task<bool> CompleteAttemptAsync(JobLease lease, AttemptCompletion completion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests cancellation. <b>Atomic</b>: a <see cref="JobState.Scheduled"/> or <see cref="JobState.Enqueued"/> job becomes
    /// <see cref="JobState.Cancelled"/> at once and will never be claimed; a running job gets <see cref="JobExecution.CancelRequested"/> = true,
    /// which its node learns from <see cref="HeartbeatAsync"/>.
    /// </summary>
    Task<CancelResult> RequestCancellationAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replays a <see cref="JobState.DeadLettered"/>, <see cref="JobState.Cancelled"/>, <see cref="JobState.Expired"/> or
    /// <see cref="JobState.Skipped"/> job. <b>Atomic</b>, and only from these states (returns false otherwise): the job becomes
    /// <see cref="JobState.Enqueued"/> with <c>DueAt = now</c>, <see cref="JobExecution.RetryBudgetStart"/> = <see cref="JobExecution.Attempt"/>
    /// (a fresh budget; the attempt number keeps counting), its error code cleared and no time-to-live left (<see cref="JobExecution.ExpiresAt"/> null).
    /// </summary>
    Task<bool> ReplayAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes a job that has not started. <b>Atomic</b>, and only from <see cref="JobState.Scheduled"/> or <see cref="JobState.Enqueued"/>
    /// (returns false otherwise): a non-null <paramref name="dueAt"/> sets <see cref="JobExecution.DueAt"/> and the state
    /// (<see cref="JobState.Scheduled"/> when after <paramref name="now"/>, else <see cref="JobState.Enqueued"/> due now); a non-null
    /// <paramref name="payload"/> replaces the payload, written at <paramref name="payloadVersion"/>.
    /// </summary>
    Task<bool> UpdatePendingJobAsync(
        JobId jobId, DateTimeOffset? dueAt, string? payload, int payloadVersion, DateTimeOffset now, CancellationToken cancellationToken = default);

    // ---------------------------------------------------------------- nodes

    /// <summary>
    /// Upserts the node (status <see cref="NodeStatus.Active"/>, <see cref="NodeInfo.LastHeartbeatAt"/> = now) and returns the ids of the jobs
    /// running on it whose cancellation was requested. A node marked dead that heartbeats again becomes active but does not get its released jobs back.
    /// </summary>
    Task<IReadOnlyList<JobId>> HeartbeatAsync(NodeInfo node, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// The last heartbeat of every active node by node id, each written with that node's own clock: only good to tell whether it changed since it
    /// was last read, never to compare with the caller's clock.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTimeOffset>> GetHeartbeatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// <b>Atomic</b>: marks each active node of <paramref name="silent"/> whose last heartbeat is still the one given there as
    /// <see cref="NodeStatus.Dead"/> (a node that has sent another since is left alone), and releases its running jobs: each attempt finishes as <see cref="AttemptOutcome.Released"/> (not counting toward retries) and the job
    /// becomes <see cref="JobState.Enqueued"/> with <c>DueAt = now</c>; its <see cref="JobExecution.NodeId"/> keeps the dead node, the last one that
    /// ran it, as after any completion. Safe to call from every node concurrently. Returns the released job ids.
    /// </summary>
    Task<IReadOnlyList<JobId>> MarkDeadNodesAsync(IReadOnlyDictionary<string, DateTimeOffset> silent, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Marks a node <see cref="NodeStatus.Stopped"/> after a graceful shutdown (its jobs were released through <see cref="CompleteAttemptAsync"/>).</summary>
    Task StopNodeAsync(string nodeId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Every known node, whatever its status (active, stopped or dead).</summary>
    Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken = default);

    // ---------------------------------------------------------------- recurring jobs

    /// <summary>The recurring job with this name, or null when it does not exist.</summary>
    Task<RecurringJob?> GetRecurringJobAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// A page of recurring jobs ordered by <see cref="RecurringJob.Name"/> (ordinal), of the job type <paramref name="jobName"/> when set. The
    /// cursor is opaque and stable under inserts.
    /// </summary>
    Task<Page<RecurringJob>> QueryRecurringJobsAsync(string? jobName, string? cursor, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The recurring jobs a node must look at, at most <paramref name="limit"/>: of a job type in <paramref name="jobNames"/>, and either not
    /// paused with <see cref="RecurringJob.NextDueAt"/> at or before <paramref name="now"/>, or with a pending marker
    /// (<see cref="RecurringJob.PendingSince"/>) at or before <paramref name="staleBefore"/>, paused or not (the occurrence was claimed before
    /// the pause). Ordered by the earlier of the two instants, then by name.
    /// </summary>
    Task<IReadOnlyList<RecurringJob>> GetDueRecurringJobsAsync(
        DateTimeOffset now, DateTimeOffset staleBefore, IReadOnlyCollection<string> jobNames, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or replaces a recurring job's definition. <b>Atomic per name.</b> With <see cref="RecurringJobWrite.ExpectedRevision"/> 0, inserts
    /// it with revision 1 if absent, else returns false. Otherwise replaces every field and sets the revision to
    /// <see cref="RecurringJobWrite.ExpectedRevision"/> + 1, only if the stored revision and <see cref="RecurringJob.LastOccurrence"/> equal the
    /// expected ones (else returns false and changes nothing). The stored pending marker is kept: an edit never drops a claimed occurrence.
    /// </summary>
    Task<bool> SaveRecurringJobAsync(RecurringJobWrite write, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a recurring job's cursor: sets <see cref="RecurringJob.LastOccurrence"/>, <see cref="RecurringJob.NextDueAt"/>, the pending marker
    /// and adds <see cref="RecurringJobAdvance.OccurrencesAdded"/> to <see cref="RecurringJob.OccurrenceCount"/>, only if the stored revision,
    /// last occurrence and <see cref="RecurringJob.PendingSince"/> equal the expected ones. <b>Atomic.</b> Does not change the revision. The
    /// claim of an occurrence (marker set), the takeover of a stale marker, and the push of a stuck job all go through it.
    /// </summary>
    Task<bool> TryAdvanceRecurringJobAsync(RecurringJobAdvance advance, CancellationToken cancellationToken = default);

    /// <summary>Deletes a recurring job, at <paramref name="expectedRevision"/> when set. <b>Atomic.</b> False when nothing was deleted. Its executions are kept.</summary>
    Task<bool> RemoveRecurringJobAsync(string name, long? expectedRevision, CancellationToken cancellationToken = default);

    // ---------------------------------------------------------------- logs, progress, audit

    /// <summary>Appends <c>ILogger</c> lines written during executions. Order within a call is preserved.</summary>
    Task AppendLogsAsync(IReadOnlyList<ExecutionLogEntry> entries, CancellationToken cancellationToken = default);

    /// <summary>The log lines of a job, oldest first; of one attempt when <paramref name="attempt"/> is set.</summary>
    Task<IReadOnlyList<ExecutionLogEntry>> GetLogsAsync(JobId jobId, int? attempt = null, CancellationToken cancellationToken = default);

    /// <summary>Records a running job's progress, in percent, shown in the dashboard. Does nothing when the job does not exist.</summary>
    Task SetProgressAsync(JobId jobId, int percent, CancellationToken cancellationToken = default);

    /// <summary>Appends an entry to the audit log (who changed what, from code, the dashboard or MCP).</summary>
    Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken = default);

    /// <summary>Audit entries, newest first.</summary>
    Task<Page<AuditEntry>> QueryAuditAsync(AuditQuery query, CancellationToken cancellationToken = default);

    // ---------------------------------------------------------------- approvals

    /// <summary>Inserts or replaces the approval request with <see cref="ApprovalRequest.Id"/> (ids come from a counter, see <see cref="IncrementCounterAsync"/>).</summary>
    Task SaveApprovalAsync(ApprovalRequest approval, CancellationToken cancellationToken = default);

    /// <summary>The approval request with this id, or null.</summary>
    Task<ApprovalRequest?> GetApprovalAsync(long id, CancellationToken cancellationToken = default);

    /// <summary>
    /// A page of approval requests, newest first (by <see cref="ApprovalRequest.Id"/> descending), in <see cref="ApprovalQuery.State"/> when set.
    /// The state filter runs in the storage, so a page of pending requests never reads the decided ones. The cursor is stable under inserts.
    /// </summary>
    Task<Page<ApprovalRequest>> QueryApprovalsAsync(ApprovalQuery query, CancellationToken cancellationToken = default);

    // ---------------------------------------------------------------- key-value and counters

    /// <summary>Reads a stored value: LLM outputs (scope <c>job:{id}</c>, so a retry reuses them), workflow step results, and so on.</summary>
    Task<string?> GetValueAsync(string scope, string key, CancellationToken cancellationToken = default);

    /// <summary>Upserts a value. Durable once the task completes (an LLM output is stored before <c>HandleOutputAsync</c> runs). Values of scope <c>job:{id}</c> are deleted with the job.</summary>
    Task SetValueAsync(string scope, string key, string value, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds <paramref name="delta"/> to a counter shared by all nodes and returns the new value. <b>Atomic.</b> The counter starts at 0 and is
    /// forgotten after <paramref name="expiresAt"/>. Adding 0 reads it: a missing counter returns 0 and is not stored, an existing one takes the new expiry. Used for tokens per minute (per model and rate-limit key), cost per UTC day (per queue) and the throughput series (finished executions per
    /// UTC minute, hour and day, see <see cref="IJobScheduler.GetThroughputAsync"/>).
    /// </summary>
    Task<long> IncrementCounterAsync(string key, long delta, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);

    // ---------------------------------------------------------------- retention

    /// <summary>Deletes jobs in one of <paramref name="states"/> whose <see cref="JobExecution.FinishedAt"/> is before <paramref name="finishedBefore"/>, with their attempts, logs and values. Returns how many were deleted.</summary>
    Task<int> PurgeFinishedJobsAsync(DateTimeOffset finishedBefore, IReadOnlyCollection<JobState> states, CancellationToken cancellationToken = default)
        => PurgeFinishedJobsAsync(finishedBefore, states, null, null, cancellationToken);

    /// <summary>
    /// Deletes jobs in one of <paramref name="states"/> whose <see cref="JobExecution.FinishedAt"/> is before <paramref name="finishedBefore"/>, with their attempts, logs and values,
    /// among those named in <paramref name="onlyJobNames"/> (every job when null) and not named in <paramref name="exceptJobNames"/>. Expired values and counters are
    /// collected only when <paramref name="onlyJobNames"/> is null, so a caller that purges named jobs also runs a purge without that list. Returns how many jobs were deleted.
    /// </summary>
    Task<int> PurgeFinishedJobsAsync(
        DateTimeOffset finishedBefore, IReadOnlyCollection<JobState> states, IReadOnlyCollection<string>? onlyJobNames, IReadOnlyCollection<string>? exceptJobNames, CancellationToken cancellationToken = default);
}
