namespace Cronlyn.Storage;

/// <summary>A job to insert.</summary>
internal sealed record NewJob
{
    /// <summary>The id of the execution to create; returned as is unless a deduplication check finds an existing job.</summary>
    public required JobId Id { get; init; }

    /// <summary>The registered job name, which selects the code that runs it.</summary>
    public required string JobName { get; init; }

    /// <summary><see cref="JobState.Enqueued"/> (due now), <see cref="JobState.Scheduled"/> (due later) or <see cref="JobState.Skipped"/>.</summary>
    public required JobState State { get; init; }

    /// <summary>The queue the job waits in. <c>default</c> by default.</summary>
    public string Queue { get; init; } = "default";

    /// <summary>The payload as JSON, at <see cref="PayloadVersion"/>; null for a job with no payload.</summary>
    public string? Payload { get; init; }

    /// <summary>The version the payload was written at, so later code can migrate it. 1 by default.</summary>
    public int PayloadVersion { get; init; } = 1;

    /// <summary>When the job was created; the deduplication window and the query order use it.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the job is due to run.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>When a job that has not started yet expires instead of running; null for never.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Deduplicates enqueues of the same job name within the idempotency window (see <see cref="IdempotencyWindowStart"/>).</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>With <see cref="IdempotencyKey"/>: an existing job created at or after this instant deduplicates.</summary>
    public DateTimeOffset? IdempotencyWindowStart { get; init; }

    /// <summary>
    /// With <see cref="IdempotencyKey"/>: when the key's holder deduplicates and has not started (<see cref="JobState.Scheduled"/> or
    /// <see cref="JobState.Enqueued"/>), its payload, payload version, due time, state, expiry and concurrency key are replaced with this job's;
    /// when it has started or finished, this job is inserted and takes the key over.
    /// </summary>
    public bool Debounce { get; init; }

    /// <summary>Unique key of a recurring occurrence (for example <c>nightly-report@2026-12-05T01:00:00Z</c>): a second job with the same key is never inserted.</summary>
    public string? OccurrenceKey { get; init; }

    /// <summary>The recurring job this execution belongs to; null for a one-off job.</summary>
    public string? RecurringJobName { get; init; }

    /// <summary>Inserts the job as <see cref="JobState.Skipped"/> when another execution of <see cref="RecurringJobName"/> is running (overlap policy <c>Skip</c>).</summary>
    public bool SkipIfRecurringJobRunning { get; init; }

    /// <summary>The key that <see cref="ConcurrencyLimit.MaxPerKey"/> counts running jobs by; null when the job has no per-key limit.</summary>
    public string? ConcurrencyKey { get; init; }

    /// <summary>
    /// The tenant the job belongs to, or null. Once a queue holds a job with a tenant, claims in that queue go round-robin between its tenants
    /// (see <see cref="IJobStorage.TryAcquireAsync"/>); the jobs without a tenant share one turn.
    /// </summary>
    public string? Tenant { get; init; }

    /// <summary>Roles a node must all have to claim the job.</summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = [];

    /// <summary>Free-form metadata: trace parent, chain continuations, LLM usage, workflow ids.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The job's tags, already validated, stored atomically with the job and searchable through <see cref="JobQuery.Tags"/>. With
    /// <see cref="Debounce"/>, a holder that is updated takes these tags in place of its own.
    /// </summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = Empty;

    internal static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>The jobs of one job name and queue in the <see cref="JobState.Enqueued"/> state, from <see cref="IJobStorage.GetBacklogAsync"/>.</summary>
/// <param name="JobName">The job name.</param>
/// <param name="Queue">The queue.</param>
/// <param name="Count">How many jobs of the name wait in the queue.</param>
/// <param name="OldestDueAt">The earliest due time among them.</param>
internal sealed record QueueBacklog(string JobName, string Queue, long Count, DateTimeOffset OldestDueAt);

/// <summary>The outcome of <see cref="IJobStorage.EnqueueAsync"/>.</summary>
/// <param name="Id">The id of the inserted job, or of the existing job that deduplicated it.</param>
/// <param name="Created">False when an idempotency or occurrence key matched an existing job and nothing was inserted.</param>
internal sealed record EnqueueResult(JobId Id, bool Created);

/// <summary>What a node asks for when it claims the next job through <see cref="IJobStorage.TryAcquireAsync"/>.</summary>
internal sealed record AcquireRequest
{
    /// <summary>The claiming node, recorded on the job and its new attempt.</summary>
    public required string NodeId { get; init; }

    /// <summary>The node's roles; only jobs whose required roles are all in this list are claimed.</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>Queues in priority order.</summary>
    public required IReadOnlyList<string> Queues { get; init; }

    /// <summary>The job names this node can run (registered in its code).</summary>
    public required IReadOnlyCollection<string> JobNames { get; init; }

    /// <summary>Concurrency limits by job name.</summary>
    public IReadOnlyDictionary<string, ConcurrencyLimit> Limits { get; init; } = new Dictionary<string, ConcurrencyLimit>(StringComparer.Ordinal);

    /// <summary>The current time: a scheduled job is claimable once due at or before it, and it becomes the attempt's start time.</summary>
    public required DateTimeOffset Now { get; init; }
}

/// <summary>The concurrency limits of one job name, enforced across all nodes.</summary>
/// <param name="MaxConcurrency">At most this many running jobs of the name; null for no limit.</param>
/// <param name="MaxPerKey">At most this many running jobs of the name with the same <see cref="JobExecution.ConcurrencyKey"/>; null for no limit.</param>
internal sealed record ConcurrencyLimit(int? MaxConcurrency, int? MaxPerKey);

/// <summary>A claimed job: the job as claimed (already <see cref="JobState.Running"/>) and the attempt number to complete.</summary>
internal sealed record JobLease(JobExecution Job, string NodeId, int Attempt);

/// <summary>How a leased attempt ended, passed to <see cref="IJobStorage.CompleteAttemptAsync"/>.</summary>
internal sealed record AttemptCompletion
{
    /// <summary>The attempt's outcome, stored on its attempt row.</summary>
    public required AttemptOutcome Outcome { get; init; }

    /// <summary>The state the job moves to, as decided by the engine (retry, dead letter, success, release).</summary>
    public required JobState NewState { get; init; }

    /// <summary>When the attempt finished.</summary>
    public required DateTimeOffset FinishedAt { get; init; }

    /// <summary>The new due time when <see cref="NewState"/> is <see cref="JobState.Scheduled"/> or <see cref="JobState.Enqueued"/>.</summary>
    public DateTimeOffset? NextDueAt { get; init; }

    /// <summary>False for released and throttled attempts.</summary>
    public bool CountsTowardRetries { get; init; } = true;

    /// <summary>The full name of the exception type, for a failed attempt.</summary>
    public string? ExceptionType { get; init; }

    /// <summary>The exception message, for a failed attempt.</summary>
    public string? ExceptionMessage { get; init; }

    /// <summary>The full exception text, stack trace included, for a failed attempt.</summary>
    public string? ExceptionDetails { get; init; }

    /// <summary>The Cronlyn error code of the failure, for example <c>CRN-PAYLOAD-NO-MIGRATION</c>, stored on the attempt and the job.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The job result as JSON, for <see cref="IJob{TPayload, TResult}"/>.</summary>
    public string? Result { get; init; }

    /// <summary>Merged into the attempt's metadata (model used, fallback, token usage).</summary>
    public IReadOnlyDictionary<string, string>? AttemptMetadata { get; init; }

    /// <summary>Jobs to insert in the same transaction (continuations, compensations).</summary>
    public IReadOnlyList<NewJob> FollowUpJobs { get; init; } = [];
}

/// <summary>A recurring job as written in code, seeded at startup through <see cref="IJobStorage.SeedRecurringJobAsync"/>.</summary>
internal sealed record RecurringJobSeed
{
    /// <summary>The recurring job's name, which is also the job name it enqueues.</summary>
    public required string Name { get; init; }

    /// <summary>The cron expression written in code.</summary>
    public required string Cron { get; init; }

    /// <summary>The IANA time zone the cron expression is read in; null for UTC.</summary>
    public string? TimeZone { get; init; }

    /// <summary>The payload as JSON passed to each occurrence; null for a job with no payload.</summary>
    public string? Payload { get; init; }

    /// <summary>The seed time: a new recurring job's first occurrence is strictly after it.</summary>
    public required DateTimeOffset Now { get; init; }
}

/// <summary>A runtime change to a recurring job (schedule, pause, resume); null fields are left unchanged.</summary>
internal sealed record RecurringJobUpdate
{
    /// <summary>The recurring job to change.</summary>
    public required string Name { get; init; }

    /// <summary>The new cron expression, or null to keep the current one.</summary>
    public string? Cron { get; init; }

    /// <summary>The new time zone, or null to keep the current one.</summary>
    public string? TimeZone { get; init; }

    /// <summary>
    /// True to pause, false to resume, null to leave the pause state unchanged. A pause stores <see cref="PauseReason"/>,
    /// <see cref="UpdatedBy"/> and <see cref="Now"/> as the pause's reason, author and time; a resume clears them.
    /// </summary>
    public bool? IsPaused { get; init; }

    /// <summary>Why the job is paused, with <see cref="IsPaused"/> true; null for no reason.</summary>
    public string? PauseReason { get; init; }

    /// <summary>Set on resume to the resume time, so occurrences missed while paused are not caught up.</summary>
    public DateTimeOffset? LastOccurrence { get; init; }

    /// <summary>When the change is made.</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>Who made the change (the actor's name), shown with the recurring job; null keeps the previous value.</summary>
    public string? UpdatedBy { get; init; }
}

/// <summary>Filters and paging for <see cref="IJobStorage.QueryJobsAsync"/> and <see cref="IJobStorage.CountJobsAsync"/>; every filter set must match.</summary>
internal sealed record JobQuery
{
    /// <summary>Only jobs with this exact name.</summary>
    public string? JobName { get; init; }

    /// <summary>Only jobs in one of these states.</summary>
    public IReadOnlyCollection<JobState>? States { get; init; }

    /// <summary>Only jobs in this exact queue.</summary>
    public string? Queue { get; init; }

    /// <summary>Only executions of this recurring job.</summary>
    public string? RecurringJobName { get; init; }

    /// <summary>Only jobs whose <see cref="JobExecution.NodeId"/> (the node that claimed them last) is this one.</summary>
    public string? NodeId { get; init; }

    /// <summary>Only jobs due at or before this instant.</summary>
    public DateTimeOffset? DueAtOrBefore { get; init; }

    /// <summary>Only jobs created at or after this instant.</summary>
    public DateTimeOffset? CreatedAtOrAfter { get; init; }

    /// <summary>Only jobs created strictly before this instant.</summary>
    public DateTimeOffset? CreatedBefore { get; init; }

    /// <summary>Only jobs that carry every one of these tags (exact, ordinal key and value).</summary>
    public IReadOnlyDictionary<string, string>? Tags { get; init; }

    /// <summary>Reverses the <see cref="IJobStorage.QueryJobsAsync"/> order: <see cref="JobExecution.CreatedAt"/> ascending, then id ascending.</summary>
    public bool OldestFirst { get; init; }

    /// <summary>The opaque cursor of the page to read, from a previous <see cref="Page{T}.NextCursor"/>; null for the first page.</summary>
    public string? Cursor { get; init; }

    /// <summary>The maximum number of jobs per page. 50 by default.</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>Filters for <see cref="IJobStorage.QueryAuditAsync"/>; every filter set must match (exact, case-sensitive).</summary>
internal sealed record AuditQuery
{
    /// <summary>Only entries about this job id or recurring job name.</summary>
    public string? Target { get; init; }

    /// <summary>Only entries made by this identity (or <c>code</c>).</summary>
    public string? Actor { get; init; }

    /// <summary><c>code</c>, <c>dashboard</c> or <c>mcp</c>.</summary>
    public string? Source { get; init; }

    /// <summary>Only entries for this action, for example <c>retry</c>, <c>pause</c> or an MCP tool name.</summary>
    public string? Action { get; init; }

    /// <summary>Only entries at or after this instant.</summary>
    public DateTimeOffset? AtOrAfter { get; init; }

    /// <summary>Only entries strictly before this instant.</summary>
    public DateTimeOffset? Before { get; init; }

    /// <summary>The opaque cursor of the page to read, from a previous <see cref="Page{T}.NextCursor"/>; null for the first page.</summary>
    public string? Cursor { get; init; }

    /// <summary>The maximum number of entries per page. 50 by default.</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>Filters for <see cref="IJobStorage.QueryApprovalsAsync"/>.</summary>
internal sealed record ApprovalQuery
{
    /// <summary>Only requests in this state; null: every state.</summary>
    public ApprovalState? State { get; init; }

    /// <summary>The opaque cursor of the page to read, from a previous <see cref="Page{T}.NextCursor"/>; null for the first page.</summary>
    public string? Cursor { get; init; }

    /// <summary>The maximum number of requests per page. 50 by default.</summary>
    public int Limit { get; init; } = 50;
}
