using System.Text.Json;

namespace Cronlyn;

/// <summary>Enqueues, schedules and manages jobs. Registered as a scoped service: with the EF Core provider it joins the scope's DbContext transaction.</summary>
public interface IJobScheduler
{
    /// <summary>Stores the job and returns its id; it runs as soon as a worker is free.</summary>
    /// <remarks>The payload is an <see cref="object"/> because C# cannot infer it from <typeparamref name="TJob"/>. Analyzer CRN031 checks it at compile time and Cronlyn checks it again at runtime.</remarks>
    Task<JobId> EnqueueAsync<TJob>(object payload, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class;

    /// <summary>Enqueues a job that takes no payload (<see cref="IJob"/>).</summary>
    Task<JobId> EnqueueAsync<TJob>(EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob;

    /// <summary>Enqueues a job by name with a JSON payload (MCP, dashboard, tests).</summary>
    Task<JobId> EnqueueAsync(string jobName, JsonElement? payload = null, EnqueueOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores 1 to 1000 jobs in one transaction, all or none, and returns their ids in the order of <paramref name="jobs"/>; a job whose
    /// idempotency key is already stored answers that job's id. One invalid request refuses the whole batch with an error whose message starts
    /// with <c>jobs[index]:</c>.
    /// </summary>
    /// <exception cref="CronlynException">The batch is empty or has more than 1000 requests, or one request is invalid (<c>CRN-INVALID-REQUEST</c>).</exception>
    /// <exception cref="NotSupportedException">This scheduler does not enqueue batches.</exception>
    Task<IReadOnlyList<JobId>> EnqueueManyAsync(IReadOnlyList<JobRequest> jobs, CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} does not enqueue batches.");

    /// <summary>Runs the job once <paramref name="delay"/> has elapsed. Its state is <see cref="JobState.Scheduled"/> until then.</summary>
    Task<JobId> ScheduleAsync<TJob>(object payload, TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class;

    /// <summary>Runs the job at <paramref name="runAt"/>, never before.</summary>
    Task<JobId> ScheduleAsync<TJob>(object payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class;

    /// <summary>Schedules a job by name with a JSON payload.</summary>
    Task<JobId> ScheduleAsync(string jobName, JsonElement? payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Runs a job that takes no payload (<see cref="IJob"/>) once <paramref name="delay"/> has elapsed.</summary>
    Task<JobId> ScheduleAsync<TJob>(TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob;

    /// <summary>Runs a job that takes no payload (<see cref="IJob"/>) at <paramref name="runAt"/>, never before.</summary>
    Task<JobId> ScheduleAsync<TJob>(DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob;

    /// <summary>
    /// Creates the recurring job <paramref name="recurringJobName"/> of <typeparamref name="TJob"/>, or replaces its schedule and payload.
    /// Idempotent: the same schedule and payload change nothing and are not audited. A change of timing restarts the schedule at the change.
    /// </summary>
    /// <exception cref="CronlynException"><c>CRN-SCHED-INVALID</c> (the message names the field), <c>CRN-RECURRING-CONFLICT</c> (the name belongs to another job type).</exception>
    Task<RecurringJobChange> AddOrUpdateRecurringAsync<TJob>(string recurringJobName, RecurringSchedule schedule, object? payload = null, CancellationToken cancellationToken = default)
        where TJob : class;

    /// <summary>Creates or replaces the recurring job <paramref name="recurringJobName"/> of the job type <paramref name="jobName"/>, with a JSON payload (MCP, HTTP, dashboard).</summary>
    /// <exception cref="CronlynException"><c>CRN-SCHED-INVALID</c> (the message names the field), <c>CRN-RECURRING-CONFLICT</c> (the name belongs to another job type).</exception>
    Task<RecurringJobChange> AddOrUpdateRecurringAsync(string recurringJobName, string jobName, RecurringSchedule schedule, JsonElement? payload = null, CancellationToken cancellationToken = default);

    /// <summary>Removes a recurring job created at runtime; its executions are kept. False when it does not exist. Recorded in the audit log.</summary>
    /// <exception cref="CronlynException"><c>CRN-RECURRING-DECLARED</c>: it is declared in code or configuration, and the next start would bring it back.</exception>
    Task<bool> RemoveRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default);

    /// <summary>The recurring job with this name, or null.</summary>
    Task<RecurringJob?> GetRecurringJobAsync(string recurringJobName, CancellationToken cancellationToken = default);

    /// <summary>A page of recurring jobs ordered by name, of the job type <paramref name="jobName"/> when set; pass <see cref="Page{T}.NextCursor"/> back for the next page.</summary>
    Task<Page<RecurringJob>> QueryRecurringJobsAsync(string? jobName = null, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// The next occurrences a schedule not stored yet would have as the recurring job <paramref name="recurringJobName"/> of the job type
    /// <paramref name="jobName"/>, with the calendars of the schedule and the job type applied. Stores nothing.
    /// </summary>
    Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string recurringJobName, string jobName, RecurringSchedule schedule, int count = 5, CancellationToken cancellationToken = default);

    /// <summary>
    /// No new execution is created until the recurring job is resumed. The optional <paramref name="reason"/> (at most 500 characters) is stored
    /// with who paused it and when, and shown with the pause in the dashboard, MCP, the HTTP API and the diagnosis. Recorded in the audit log.
    /// </summary>
    /// <exception cref="CronlynException"><see cref="CronlynErrorCodes.InvalidRequest"/>: the reason is longer than 500 characters.
    /// <c>CRN-NOT-FOUND</c>: no recurring job has this name.</exception>
    Task PauseRecurringAsync(string recurringJobName, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>Occurrences resume from the next one due; those missed while paused are not caught up. The pause reason is cleared.</summary>
    /// <exception cref="CronlynException"><c>CRN-NOT-FOUND</c>: no recurring job has this name.</exception>
    Task ResumeRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default);

    /// <summary>Starts an execution now, whatever the overlap policy; the next scheduled run does not move.</summary>
    /// <exception cref="CronlynException"><c>CRN-NOT-FOUND</c>: no recurring job has this name.</exception>
    Task<JobId> TriggerRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default);

    /// <summary>The next occurrences of a recurring job, in the schedule's local time, with its calendars applied.</summary>
    /// <exception cref="CronlynException"><c>CRN-NOT-FOUND</c>: no recurring job has this name.</exception>
    Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string recurringJobName, int count = 5, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates one execution per occurrence of the recurring job in [<paramref name="first"/>, <paramref name="last"/>], both in the past, at most
    /// 1000. Each is keyed by its occurrence, like the runs a node creates, so an occurrence that already has an execution gets no second one,
    /// and a second backfill of the same range creates nothing. Occurrences its skip calendars block are recorded skipped. With
    /// <paramref name="dryRun"/>, nothing is created. Recorded in the audit log, unless <paramref name="dryRun"/>.
    /// </summary>
    /// <exception cref="CronlynException"><c>CRN-BACKFILL-RANGE</c>: the range ends in the future or before it starts, or has more than 1000 occurrences.
    /// <c>CRN-SCHED-INVALID</c>: the schedule is measured from the end of the previous run. <c>CRN-NOT-FOUND</c>: no recurring job has this name.</exception>
    Task<BackfillResult> BackfillAsync(string recurringJobName, DateTimeOffset first, DateTimeOffset last, bool dryRun = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Why the job has not run, or does not run yet: checks the recurring job (paused, its last occurrence missed, skipped for an overlap or a
    /// holiday), its queue, the live nodes and their roles, its concurrency and rate limits, and its latest waiting (else latest) execution
    /// (LLM limits, token budget, expiry, due time). Read-only.
    /// </summary>
    Task<JobDiagnosis> DiagnoseAsync(string jobName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Why this execution has not run, or does not run yet: the checks of <see cref="DiagnoseAsync(string, CancellationToken)"/>, about this
    /// execution; null when no execution has this id. Read-only.
    /// </summary>
    Task<JobDiagnosis?> DiagnoseAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// No job of the queue starts until it is resumed, on any node; running jobs finish, and jobs can still be enqueued in it. The optional
    /// <paramref name="reason"/> (at most 500 characters) is stored with who paused it and when. Recorded in the audit log.
    /// </summary>
    /// <exception cref="CronlynException"><see cref="CronlynErrorCodes.InvalidRequest"/>: the reason is longer than 500 characters.</exception>
    Task PauseQueueAsync(string queue, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>The queue's waiting jobs start again, in their usual order. The pause reason is cleared. Recorded in the audit log.</summary>
    Task ResumeQueueAsync(string queue, CancellationToken cancellationToken = default);

    /// <summary>The queues this application knows (<see cref="CronlynBuilder.Queues"/>, the queues of its jobs and <c>default</c>), in priority order, and whether each is paused.</summary>
    Task<IReadOnlyList<QueueStatus>> GetQueuesAsync(CancellationToken cancellationToken = default);

    /// <summary>The nodes that ever sent a heartbeat, by id: status, roles, the queues each claims, start time and last heartbeat.</summary>
    Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// What needs attention, most serious first, from what storage holds: jobs with no success within their
    /// <see cref="JobBuilderExtensions.RequireSuccessWithin{T}"/> window, waiting jobs no live node can run, dead-lettered jobs per job name,
    /// paused recurring jobs and queues, and nodes marked dead in the last 24 hours; and the overall status.
    /// </summary>
    Task<SchedulerHealth> GetHealthAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// How many executions reached each final state per UTC minute, hour or day across every node, oldest bucket first, the last one being the
    /// current, partial bucket; 0 in a bucket nobody wrote. Not available over HTTP (<see cref="CronlynBuilder.UseApi"/>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="range"/> is not a defined <see cref="ThroughputRange"/>.</exception>
    /// <exception cref="NotSupportedException">This scheduler does not count executions.</exception>
    Task<IReadOnlyList<ThroughputBucket>> GetThroughputAsync(ThroughputRange range, CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} does not count executions.");

    /// <summary>
    /// Changes the due time, the payload (as JSON), or both, of a job that has not started (<see cref="JobState.Scheduled"/> or
    /// <see cref="JobState.Enqueued"/>); a null argument leaves its field as it is, so a payload cannot be cleared. A due time in the past makes
    /// the job due now. Returns false, and changes nothing, once the job has started or finished, or when it does not exist. Recorded in the
    /// audit log.
    /// </summary>
    /// <exception cref="System.Text.Json.JsonException">The payload does not match the job's payload type.</exception>
    Task<bool> UpdateAsync(JobId jobId, DateTimeOffset? runAt = null, JsonElement? payload = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the job once it is finished (succeeded, skipped, expired, cancelled or dead-lettered), or as it is when <paramref name="timeout"/> elapses; null
    /// when it does not exist or was deleted meanwhile. A job waiting for its next retry has not finished. Reads the storage every second, on
    /// the registered <see cref="TimeProvider"/>; <paramref name="cancellationToken"/> stops the wait, not the job.
    /// </summary>
    Task<JobExecution?> WaitForCompletionAsync(JobId jobId, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a job and returns what it did: <see cref="CancelResult.Cancelled"/> for one that had not started (it never runs),
    /// <see cref="CancelResult.Requested"/> for a running one (its token is signalled within a second, on any node), or
    /// <see cref="CancelResult.AlreadyFinished"/> or <see cref="CancelResult.NotFound"/>, which change nothing. Recorded in the audit log.
    /// </summary>
    Task<CancelResult> CancelAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a dead-lettered, cancelled, expired or skipped job again, with a fresh retry budget and no time-to-live left
    /// (<see cref="JobContext.Attempt"/> keeps counting). Returns false, and changes nothing, for any other state or an unknown id: a succeeded
    /// job is never replayed in place. Recorded in the audit log.
    /// </summary>
    Task<bool> RetryAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs again every job that matches <paramref name="filter"/>, each as <see cref="RetryAsync"/> does (a fresh retry budget, one
    /// <c>retry</c> audit entry per job): dead-lettered jobs without <see cref="JobFilter.State"/>, else jobs in that state. Walks the jobs
    /// oldest first, leaving out the ones created after the call started, so each job is changed once. Returns how many were replayed; a job
    /// changed meanwhile by someone else is skipped and not counted.
    /// </summary>
    /// <exception cref="CronlynException">
    /// <see cref="CronlynErrorCodes.InvalidRequest"/>: the filter has no criterion, or its state is not one <see cref="RetryAsync"/> accepts.
    /// </exception>
    Task<int> RetryManyAsync(JobFilter filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels every job that matches <paramref name="filter"/>, each as <see cref="CancelAsync"/> does (one <c>cancel</c> audit entry per job):
    /// waiting and running jobs without <see cref="JobFilter.State"/>, else jobs in that state. Walks the jobs as
    /// <see cref="RetryManyAsync"/> does, and returns how many were cancelled or asked to stop.
    /// </summary>
    /// <exception cref="CronlynException">
    /// <see cref="CronlynErrorCodes.InvalidRequest"/>: the filter has no criterion, or its state is not <see cref="JobState.Scheduled"/>,
    /// <see cref="JobState.Enqueued"/> or <see cref="JobState.Running"/>.
    /// </exception>
    Task<int> CancelManyAsync(JobFilter filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every job that matches <paramref name="filter"/>, in any state, each as <see cref="DeleteAsync"/> does (one <c>delete</c> audit
    /// entry per job). Walks the jobs as <see cref="RetryManyAsync"/> does, and returns how many were deleted.
    /// </summary>
    /// <exception cref="CronlynException"><see cref="CronlynErrorCodes.InvalidRequest"/>: the filter has no criterion.</exception>
    Task<int> DeleteManyAsync(JobFilter filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// A page of the jobs that match <paramref name="filter"/> (an empty filter matches every job), newest first: by creation time, then id. Pass
    /// the page's <see cref="Page{T}.NextCursor"/> back as <paramref name="cursor"/> for the next page; it is null on the last page, and a job
    /// created meanwhile never shifts the next pages.
    /// </summary>
    /// <exception cref="CronlynException"><see cref="CronlynErrorCodes.InvalidRequest"/>: <paramref name="limit"/> is not between 1 and 500.</exception>
    Task<Page<JobExecution>> QueryJobsAsync(JobFilter filter, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>Deletes a job and its attempts, logs and stored values.</summary>
    Task<bool> DeleteAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>The job with this id, with its current state, or null when it does not exist (never created, or deleted).</summary>
    Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>Returns once no job is due or running, so test assertions never race the workers.</summary>
    Task WaitUntilIdleAsync(CancellationToken cancellationToken = default);

    /// <summary>Starts a chain of continuations.</summary>
    JobChain Chain();
}

/// <summary>Per-call options for <see cref="IJobScheduler.EnqueueAsync{TJob}(object, EnqueueOptions?, CancellationToken)"/>.</summary>
public sealed class EnqueueOptions
{
    /// <summary>Enqueuing the same job name with the same key within <see cref="CronlynBuilder.IdempotencyWindow"/> returns the existing job's id.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The queue for this call, overriding the job's own queue.</summary>
    public string? Queue { get; init; }

    /// <summary>A job still waiting when this runs out is <see cref="JobState.Expired"/> and never runs.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>
    /// With <see cref="IdempotencyKey"/>: a job with the same key that has not started yet takes this call's payload and due time instead of
    /// staying as it was; once it has started, this call creates a new job. Without a key, the call is refused with
    /// <see cref="CronlynErrorCodes.InvalidRequest"/>.
    /// </summary>
    public bool Debounce { get; init; }

    /// <summary>
    /// The tenant the job runs for. The workers of a queue are shared round-robin between the tenants with waiting jobs, so one tenant's
    /// burst cannot hold back the others; jobs without a tenant share one turn. Null: no tenant.
    /// </summary>
    public string? Tenant { get; init; }

    /// <summary>
    /// Tags to find the job again: at most 20, keys of 1 to 64 letters, digits, '.', '_' or '-' (<c>cronlyn.</c> reserved), values of 1 to 200
    /// characters. A tag that breaks a rule or looks like a secret is refused with <c>CRN-INVALID-REQUEST</c>.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Tags { get; init; }

    /// <summary>Tags Cronlyn itself sets, with the reserved <c>cronlyn.</c> prefix, added to <see cref="Tags"/> unchecked.</summary>
    internal IReadOnlyDictionary<string, string>? ReservedTags { get; init; }

    /// <summary>The name of a calendar: a job due at a time it blocks is stored <see cref="JobState.Skipped"/>, with the reason.</summary>
    public string? SkipOn { get; init; }

    /// <summary>The name of a calendar: a job due at a time it blocks is due at the next instant its calendars allow.</summary>
    public string? PostponeOn { get; init; }
}

/// <summary>One job of a batch given to <see cref="IJobScheduler.EnqueueManyAsync"/>: its job name, JSON payload, options and due time.</summary>
public sealed class JobRequest
{
    /// <summary>A request for the job registered as <paramref name="jobName"/>, with its payload as JSON.</summary>
    /// <param name="jobName">The name of a registered job type.</param>
    /// <param name="payload">The payload as JSON, checked against the job's payload type; null for none.</param>
    /// <param name="options">The options of this job, as <see cref="IJobScheduler.EnqueueAsync(string, JsonElement?, EnqueueOptions?, CancellationToken)"/> takes them.</param>
    /// <param name="runAt">When the job is due; null or a past time: now.</param>
    public JobRequest(string jobName, JsonElement? payload = null, EnqueueOptions? options = null, DateTimeOffset? runAt = null)
    {
        JobName = jobName;
        Payload = payload;
        Options = options;
        RunAt = runAt;
    }

    private JobRequest(Type jobType, object? payload, EnqueueOptions? options, DateTimeOffset? runAt)
        : this(jobType.Name, null, options, runAt)
    {
        JobType = jobType;
        TypedPayload = payload;
    }

    /// <summary>
    /// The name of a registered job type. A request made by <c>Create</c> holds the class name here: the job's registered name is only
    /// known to the host's registry, so it is looked up when the batch is enqueued.
    /// </summary>
    public string JobName { get; }

    /// <summary>The payload as JSON; null for none, and for a request made by <c>Create</c>, whose payload is serialized at enqueue.</summary>
    public JsonElement? Payload { get; }

    /// <summary>The options of this job, as <see cref="IJobScheduler.EnqueueAsync(string, JsonElement?, EnqueueOptions?, CancellationToken)"/> takes them.</summary>
    public EnqueueOptions? Options { get; }

    /// <summary>When the job is due; null or a past time: now.</summary>
    public DateTimeOffset? RunAt { get; }

    /// <summary>The job class of a request made by <c>Create</c>: its registered name and payload serializer are used at enqueue.</summary>
    internal Type? JobType { get; }

    /// <summary>The payload object of a request made by <c>Create</c>, serialized at enqueue.</summary>
    internal object? TypedPayload { get; }

    /// <summary>
    /// A request for the job class <typeparamref name="TJob"/>: its payload is serialized at enqueue with the job's generated JSON metadata,
    /// as <see cref="IJobScheduler.EnqueueAsync{TJob}(object, EnqueueOptions?, CancellationToken)"/> does.
    /// </summary>
    /// <remarks>The payload is an <see cref="object"/> because C# cannot infer it from <typeparamref name="TJob"/>. Analyzer CRN031 checks it at compile time and Cronlyn checks it again at enqueue.</remarks>
    public static JobRequest Create<TJob>(object payload, EnqueueOptions? options = null, DateTimeOffset? runAt = null)
        where TJob : class
        => new(typeof(TJob), payload, options, runAt);

    /// <summary>
    /// A request for the job class <typeparamref name="TJob"/>, which takes no payload, as
    /// <see cref="IJobScheduler.EnqueueAsync{TJob}(EnqueueOptions?, CancellationToken)"/> enqueues it.
    /// </summary>
    public static JobRequest Create<TJob>(EnqueueOptions? options = null, DateTimeOffset? runAt = null)
        where TJob : class, IJob
        => new(typeof(TJob), null, options, runAt);

    /// <summary>The registered job name and the payload's JSON of this request.</summary>
    internal (string JobName, string? Payload) Resolve(JobRegistry registry)
    {
        if (JobType is null)
        {
            return (JobName, Payload is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } payload ? payload.GetRawText() : null);
        }

        var definition = registry.Find(JobType) ?? throw new InvalidOperationException($"{JobType.Name} is not registered. Call cronlyn.{JobRegistry.RegistrationMethodName(JobType)}().");
        return (definition.Name, definition.SerializePayload(TypedPayload));
    }
}

/// <summary>
/// Which jobs <see cref="IJobScheduler.QueryJobsAsync"/> reads and the bulk calls (<see cref="IJobScheduler.RetryManyAsync"/>,
/// <see cref="IJobScheduler.CancelManyAsync"/>, <see cref="IJobScheduler.DeleteManyAsync"/>) change. Every criterion set must match.
/// </summary>
public sealed record JobFilter
{
    /// <summary>Only jobs with this exact name.</summary>
    public string? JobName { get; init; }

    /// <summary>Only jobs in this state.</summary>
    public JobState? State { get; init; }

    /// <summary>Only jobs in this exact queue.</summary>
    public string? Queue { get; init; }

    /// <summary>Only jobs whose last claim was by this node.</summary>
    public string? NodeId { get; init; }

    /// <summary>Only executions of this recurring job.</summary>
    public string? RecurringJobName { get; init; }

    /// <summary>Only jobs created at or after this instant.</summary>
    public DateTimeOffset? CreatedAtOrAfter { get; init; }

    /// <summary>Only jobs created strictly before this instant.</summary>
    public DateTimeOffset? CreatedBefore { get; init; }

    /// <summary>Only jobs that carry every one of these tags, key and value matching exactly.</summary>
    public IReadOnlyDictionary<string, string>? Tags { get; init; }

    /// <summary>True when no criterion is set: such a filter matches every job, which a bulk call refuses.</summary>
    internal bool IsEmpty => Tags is not { Count: > 0 } && Equals(new JobFilter { Tags = Tags });
}

/// <summary>The outcome of <see cref="IJobScheduler.BackfillAsync"/>.</summary>
/// <param name="Occurrences">Every occurrence of the range, oldest first.</param>
/// <param name="Created">How many executions were created: occurrences that already had one are not counted; 0 for a dry run.</param>
public sealed record BackfillResult(IReadOnlyList<DateTimeOffset> Occurrences, int Created);

/// <summary>A queue and whether it is paused (<see cref="IJobScheduler.PauseQueueAsync"/>).</summary>
/// <param name="Name">The queue's name.</param>
/// <param name="IsPaused">True while paused: none of its jobs starts.</param>
/// <param name="PauseReason">Why it was paused, while paused; null without a reason.</param>
/// <param name="PausedBy">Who paused it (an authenticated identity, or <c>code</c>), while paused.</param>
/// <param name="PausedAt">When it was paused, while paused.</param>
public sealed record QueueStatus(string Name, bool IsPaused, string? PauseReason = null, string? PausedBy = null, DateTimeOffset? PausedAt = null);

/// <summary>The window and bucket size <see cref="IJobScheduler.GetThroughputAsync"/> reads.</summary>
public enum ThroughputRange
{
    /// <summary>60 buckets of 1 minute, the last one the current UTC minute.</summary>
    LastHour,

    /// <summary>24 buckets of 1 hour, the last one the current UTC hour.</summary>
    LastDay,

    /// <summary>7 buckets of 1 UTC day, the last one the current UTC day.</summary>
    LastWeek,
}

/// <summary>The executions that reached each final state in one UTC minute, hour or day, across every node (<see cref="IJobScheduler.GetThroughputAsync"/>).</summary>
/// <param name="Start">The bucket's start, UTC.</param>
/// <param name="Succeeded">Executions that reached <see cref="JobState.Succeeded"/> in the bucket.</param>
/// <param name="Skipped">Executions that reached <see cref="JobState.Skipped"/>, recurring occurrences stored as skipped included.</param>
/// <param name="Expired">Executions that reached <see cref="JobState.Expired"/>.</param>
/// <param name="Cancelled">Executions that reached <see cref="JobState.Cancelled"/>.</param>
/// <param name="DeadLettered">Executions that reached <see cref="JobState.DeadLettered"/>.</param>
/// <param name="Running">For a minute bucket, the attempts every node was running at its first cycle in that minute; null for hour and day buckets.</param>
public sealed record ThroughputBucket(DateTimeOffset Start, long Succeeded, long Skipped, long Expired, long Cancelled, long DeadLettered, long? Running);

/// <summary>Who performs the actions of the current DI scope, for the audit log. The dashboard and the MCP server set it from the authenticated user.</summary>
internal sealed class CronlynActor
{
    /// <summary>The authenticated identity, or <c>code</c> for actions from application code.</summary>
    public string Name { get; set; } = "code";

    /// <summary>Where the action comes from: <c>code</c>, <c>dashboard</c>, <c>mcp</c>.</summary>
    public string Source { get; set; } = "code";

    /// <summary>The authenticated user behind the actions (dashboard, MCP); null in code.</summary>
    internal System.Security.Claims.ClaimsPrincipal? User { get; set; }
}

/// <summary>A chain of jobs: each child is enqueued when its parent succeeds, with the parent's result as payload.</summary>
public sealed class JobChain
{
    private readonly Func<JobChain, CancellationToken, Task<JobId>> _enqueue;
    private readonly List<JobChainStep> _steps = [];

    internal JobChain(Func<JobChain, CancellationToken, Task<JobId>> enqueue) => _enqueue = enqueue;

    internal IReadOnlyList<JobChainStep> Steps => _steps;

    /// <summary>Adds a step with an explicit payload (usually the first one).</summary>
    public JobChain Then<TJob>(object payload) where TJob : class
    {
        _steps.Add(new JobChainStep(typeof(TJob), payload, HasPayload: true, Compensation: null));
        return this;
    }

    /// <summary>Adds a step whose payload is the previous step's result (or a job with no payload).</summary>
    public JobChain Then<TJob>() where TJob : class
    {
        _steps.Add(new JobChainStep(typeof(TJob), null, HasPayload: false, Compensation: null));
        return this;
    }

    /// <summary>Enqueues <typeparamref name="TJob"/> when the previous step is dead-lettered.</summary>
    public JobChain CompensateWith<TJob>() where TJob : class
    {
        if (_steps.Count == 0)
        {
            throw new InvalidOperationException("CompensateWith must follow a Then step.");
        }

        _steps[^1] = _steps[^1] with { Compensation = typeof(TJob) };
        return this;
    }

    /// <summary>Enqueues the first step and returns its id.</summary>
    public Task<JobId> EnqueueAsync(CancellationToken cancellationToken = default) => _enqueue(this, cancellationToken);
}

internal sealed record JobChainStep(Type JobType, object? Payload, bool HasPayload, Type? Compensation);
