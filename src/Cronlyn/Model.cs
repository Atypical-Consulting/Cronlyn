using Microsoft.Extensions.Logging;

namespace Cronlyn;

/// <summary>Where a job (one execution) stands in its lifecycle.</summary>
public enum JobState
{
    /// <summary>Waiting for its time, or for its next retry.</summary>
    Scheduled,
    /// <summary>Due, waiting for a worker.</summary>
    Enqueued,
    /// <summary>A node is running its current attempt.</summary>
    Running,
    /// <summary>Its last attempt succeeded.</summary>
    Succeeded,
    /// <summary>Not run: an overlapping cron occurrence, or a middleware skipped it.</summary>
    Skipped,
    /// <summary>Not run: it waited longer than its time-to-live.</summary>
    Expired,
    /// <summary>Stopped on request.</summary>
    Cancelled,
    /// <summary>Failed for good; can be replayed.</summary>
    DeadLettered,
}

/// <summary>A page of results and the cursor of the next page (null on the last page).</summary>
/// <param name="Items">The page's items.</param>
/// <param name="NextCursor">Pass it back for the next page; null on the last page.</param>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>What <see cref="IJobScheduler.CancelAsync"/> did.</summary>
public enum CancelResult
{
    /// <summary>No job has this id.</summary>
    NotFound,
    /// <summary>The job had not started and is now cancelled.</summary>
    Cancelled,
    /// <summary>The job is running; its node will signal the token.</summary>
    Requested,
    /// <summary>The job had already finished.</summary>
    AlreadyFinished,
}

/// <summary>The outcome of one attempt. <see cref="TimedOut"/> is an attempt outcome, not a job state.</summary>
public enum AttemptOutcome
{
    /// <summary>The job returned without an exception.</summary>
    Succeeded,
    /// <summary>The job threw; counts toward the retry policy.</summary>
    Failed,
    /// <summary>The attempt ran longer than the job's timeout; counts toward the retry policy.</summary>
    TimedOut,
    /// <summary>The attempt was stopped on request.</summary>
    Cancelled,
    /// <summary>A middleware did not call <c>next</c>, so the job did not run.</summary>
    Skipped,
    /// <summary>Released by a stopping or dead node; does not count toward the retry policy.</summary>
    Released,
    /// <summary>Held back by a provider rate limit (HTTP 429) or a Cronlyn limit; does not count toward the retry policy.</summary>
    Throttled,
}

/// <summary>How many catch-up executions a recurring job gets for the occurrences missed while no node was up (more than 1 minute late).</summary>
public enum MisfirePolicy
{
    /// <summary>None: missed occurrences are dropped.</summary>
    Skip,
    /// <summary>One, whatever the number missed (the default).</summary>
    RunOnce,
    /// <summary>One per missed occurrence, run one after another.</summary>
    RunAll,
}

/// <summary>What happens when a recurring job's occurrence comes due while its previous run is still running.</summary>
public enum OverlapPolicy
{
    /// <summary>The new occurrence is not run and is recorded as <see cref="JobState.Skipped"/> (the default).</summary>
    Skip,
    /// <summary>The new occurrence runs alongside the previous one.</summary>
    Allow,
}

/// <summary>The liveness of a node in the cluster.</summary>
public enum NodeStatus
{
    /// <summary>Running and sending heartbeats.</summary>
    Active,
    /// <summary>Shut down gracefully, releasing its running jobs.</summary>
    Stopped,
    /// <summary>No heartbeat for longer than the dead node delay (60 seconds); its running jobs are released to other nodes.</summary>
    Dead,
}

/// <summary>One execution of a job (one row in storage), with its current state. Its attempts are read separately.</summary>
public sealed record JobExecution
{
    /// <summary>The job's id.</summary>
    public required JobId Id { get; init; }

    /// <summary>The job's name, from <see cref="CronlynJobAttribute"/>.</summary>
    public required string JobName { get; init; }

    /// <summary>Where the job stands in its lifecycle.</summary>
    public required JobState State { get; init; }

    /// <summary>The queue the job runs on.</summary>
    public string Queue { get; init; } = "default";

    /// <summary>The payload as JSON, at <see cref="PayloadVersion"/>.</summary>
    public string? Payload { get; init; }

    /// <summary>The payload's schema version; an older one is migrated before the job runs.</summary>
    public int PayloadVersion { get; init; } = 1;

    /// <summary>When the job was enqueued or scheduled.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the job is due (first run or next retry).</summary>
    public DateTimeOffset DueAt { get; init; }

    /// <summary>When its time-to-live runs out: still waiting then, it becomes <see cref="JobState.Expired"/>. Null: no time-to-live.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>When the current or last attempt started.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>When the job reached its current final state.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>The number of attempts started so far (the current attempt while running).</summary>
    public int Attempt { get; init; }

    /// <summary>The value of <see cref="Attempt"/> when the current retry budget began (0, or the attempt count at the last replay).</summary>
    public int RetryBudgetStart { get; init; }

    /// <summary>The node running the current attempt, or that ran the last one.</summary>
    public string? NodeId { get; init; }

    /// <summary>True once cancellation was requested; the running attempt's token is cancelled.</summary>
    public bool CancelRequested { get; init; }

    /// <summary>The key that keeps the same job from being enqueued twice.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>Unique key of a recurring occurrence (for example <c>nightly-report@2026-12-05T01:00:00Z</c>).</summary>
    public string? OccurrenceKey { get; init; }

    /// <summary>The recurring job that created this execution, if any.</summary>
    public string? RecurringJobName { get; init; }

    /// <summary>The key the job's concurrency limit counts by (<c>LimitConcurrency</c> with <c>perKey</c>).</summary>
    public string? ConcurrencyKey { get; init; }

    /// <summary>The tenant the job was enqueued for (<see cref="EnqueueOptions.Tenant"/>); the workers of a queue are shared round-robin between its tenants.</summary>
    public string? Tenant { get; init; }

    /// <summary>Node roles required to run the job; only a node with these roles picks it up.</summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = [];

    /// <summary>The job result as JSON, for <see cref="IJob{TPayload, TResult}"/>.</summary>
    public string? Result { get; init; }

    /// <summary>The Cronlyn error code of the last failure, for example <c>CRN-PAYLOAD-NO-MIGRATION</c>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The last progress the job reported, in percent (<see cref="JobContext.ReportProgressAsync"/>).</summary>
    public int? Progress { get; init; }

    /// <summary>Free-form metadata: trace parent, chain continuations, LLM usage, workflow ids.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The job's tags: key/value pairs set when it was created, to find it again (an order, a customer).</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>One attempt of a job, with its outcome and exception.</summary>
public sealed record JobAttempt
{
    /// <summary>The job this attempt belongs to.</summary>
    public required JobId JobId { get; init; }

    /// <summary>1 for the first attempt; keeps counting across replays.</summary>
    public required int Number { get; init; }

    /// <summary>The node that ran the attempt.</summary>
    public string? NodeId { get; init; }

    /// <summary>When the attempt started.</summary>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>When the attempt finished; null while it runs.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>How the attempt ended; null while it runs.</summary>
    public AttemptOutcome? Outcome { get; init; }

    /// <summary>False for released and throttled attempts.</summary>
    public bool CountsTowardRetries { get; init; } = true;

    /// <summary>The full type name of the exception the attempt threw.</summary>
    public string? ExceptionType { get; init; }

    /// <summary>The exception's message.</summary>
    public string? ExceptionMessage { get; init; }

    /// <summary>The exception's full text, with its stack trace.</summary>
    public string? ExceptionDetails { get; init; }

    /// <summary>The Cronlyn error code of the failure, for example <c>CRN-LLM-BUDGET-EXCEEDED</c>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Free-form metadata of the attempt, for example LLM usage.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The run summary the job set with <see cref="JobContext.Summary"/> during this attempt, redacted; null when it set none.</summary>
    public string? Summary => Metadata.GetValueOrDefault(Engine.RunReport.SummaryKey);

    /// <summary>The named metrics the job set with <see cref="JobContext.SetMetric"/> during this attempt.</summary>
    public IReadOnlyDictionary<string, double> Metrics => Engine.RunReport.MetricsOf(Metadata);
}

/// <summary>A recurring job. Its id is its job name.</summary>
public sealed record RecurringJob
{
    /// <summary>The job name; also the recurring job's id.</summary>
    public required string Name { get; init; }

    /// <summary>The current cron expression, which a runtime change may have set.</summary>
    public required string Cron { get; init; }

    /// <summary>IANA time zone id; UTC when null.</summary>
    public string? TimeZone { get; init; }

    /// <summary>The payload as JSON that each occurrence is enqueued with.</summary>
    public string? Payload { get; init; }

    /// <summary>The schedule written in code when it was last seeded. A runtime change is kept until this changes.</summary>
    public string? CodeCron { get; init; }

    /// <summary>The time zone written in code when it was last seeded; works with <see cref="CodeCron"/>.</summary>
    public string? CodeTimeZone { get; init; }

    /// <summary>True while paused: no occurrence is created.</summary>
    public bool IsPaused { get; init; }

    /// <summary>Why it was paused, while paused; null without a reason.</summary>
    public string? PauseReason { get; init; }

    /// <summary>Who paused it (an authenticated identity, or <c>code</c>), while paused.</summary>
    public string? PausedBy { get; init; }

    /// <summary>When it was paused, while paused.</summary>
    public DateTimeOffset? PausedAt { get; init; }

    /// <summary>When the recurring job was first seeded.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>The last occurrence for which an execution was created (or skipped); the next one is strictly after it.</summary>
    public DateTimeOffset? LastOccurrence { get; init; }

    /// <summary>When the recurring job was last changed.</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Who last changed it: an authenticated identity, or <c>code</c>.</summary>
    public string? UpdatedBy { get; init; }
}

/// <summary>A node (one Cronlyn process) in the cluster.</summary>
public sealed record NodeInfo
{
    /// <summary>The node's unique id.</summary>
    public required string NodeId { get; init; }

    /// <summary>The node's roles; a job that requires a role only runs on nodes with it.</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>The only queues the node claims from (<see cref="NodeOptions.Queues"/>); null when it claims from every queue.</summary>
    public IReadOnlyList<string>? Queues { get; init; }

    /// <summary>The node's liveness.</summary>
    public NodeStatus Status { get; init; } = NodeStatus.Active;

    /// <summary>When the node started.</summary>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>When the node last sent a heartbeat.</summary>
    public DateTimeOffset LastHeartbeatAt { get; init; }
}

/// <summary>One entry of the audit log: who did what, from where, with which result.</summary>
public sealed record AuditEntry
{
    /// <summary>The entry's id.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>When the action happened.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>The authenticated identity, or <c>code</c>.</summary>
    public required string Actor { get; init; }

    /// <summary><c>code</c>, <c>dashboard</c> or <c>mcp</c>.</summary>
    public required string Source { get; init; }

    /// <summary>For example <c>retry</c>, <c>pause</c>, <c>update-schedule</c>, or an MCP tool name.</summary>
    public required string Action { get; init; }

    /// <summary>A job id or a recurring job name.</summary>
    public string? Target { get; init; }

    /// <summary>The arguments as JSON.</summary>
    public string? Arguments { get; init; }

    /// <summary>What the action returned, or the error when it failed.</summary>
    public string? Result { get; init; }

    /// <summary>False when the action failed or was refused.</summary>
    public bool Succeeded { get; init; } = true;
}

/// <summary>One log line written during a job's attempt, shown in the dashboard and used to explain failures.</summary>
public sealed record ExecutionLogEntry
{
    /// <summary>The job that wrote the line.</summary>
    public required JobId JobId { get; init; }

    /// <summary>The attempt number that wrote the line.</summary>
    public required int Attempt { get; init; }

    /// <summary>When the line was written.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>The log level.</summary>
    public LogLevel Level { get; init; } = LogLevel.Information;

    /// <summary>The logger category.</summary>
    public string? Category { get; init; }

    /// <summary>The formatted message.</summary>
    public required string Message { get; init; }

    /// <summary>The logged exception's text, if any.</summary>
    public string? Exception { get; init; }
}
