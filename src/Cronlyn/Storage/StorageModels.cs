namespace Cronlyn.Storage;

/// <summary>A job to insert.</summary>
public sealed record NewJob
{
    public required JobId Id { get; init; }
    public required string JobName { get; init; }

    /// <summary><see cref="JobState.Enqueued"/> (due now), <see cref="JobState.Scheduled"/> (due later) or <see cref="JobState.Skipped"/>.</summary>
    public required JobState State { get; init; }

    public string Queue { get; init; } = "default";
    public string? Payload { get; init; }
    public int PayloadVersion { get; init; } = 1;
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset DueAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public string? IdempotencyKey { get; init; }

    /// <summary>With <see cref="IdempotencyKey"/>: an existing job created at or after this instant deduplicates.</summary>
    public DateTimeOffset? IdempotencyWindowStart { get; init; }

    public string? OccurrenceKey { get; init; }
    public string? RecurringJobName { get; init; }
    public bool SkipIfRecurringJobRunning { get; init; }
    public string? ConcurrencyKey { get; init; }
    public IReadOnlyList<string> RequiredRoles { get; init; } = [];
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

public sealed record EnqueueResult(JobId Id, bool Created);

public sealed record AcquireRequest
{
    public required string NodeId { get; init; }
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>Queues in priority order.</summary>
    public required IReadOnlyList<string> Queues { get; init; }

    /// <summary>The job names this node can run (registered in its code).</summary>
    public required IReadOnlyCollection<string> JobNames { get; init; }

    /// <summary>Concurrency limits by job name.</summary>
    public IReadOnlyDictionary<string, ConcurrencyLimit> Limits { get; init; } = new Dictionary<string, ConcurrencyLimit>();

    public required DateTimeOffset Now { get; init; }
}

public sealed record ConcurrencyLimit(int? MaxConcurrency, int? MaxPerKey);

/// <summary>A claimed job: the job as claimed (already <see cref="JobState.Running"/>) and the attempt number to complete.</summary>
public sealed record JobLease(JobExecution Job, string NodeId, int Attempt);

public sealed record AttemptCompletion
{
    public required AttemptOutcome Outcome { get; init; }
    public required JobState NewState { get; init; }
    public required DateTimeOffset FinishedAt { get; init; }

    /// <summary>The new due time when <see cref="NewState"/> is <see cref="JobState.Scheduled"/> or <see cref="JobState.Enqueued"/>.</summary>
    public DateTimeOffset? NextDueAt { get; init; }

    /// <summary>False for released and throttled attempts.</summary>
    public bool CountsTowardRetries { get; init; } = true;

    public string? ExceptionType { get; init; }
    public string? ExceptionMessage { get; init; }
    public string? ExceptionDetails { get; init; }
    public string? ErrorCode { get; init; }
    public string? Result { get; init; }

    /// <summary>Merged into the attempt's metadata (model used, fallback, token usage).</summary>
    public IReadOnlyDictionary<string, string>? AttemptMetadata { get; init; }

    /// <summary>Jobs to insert in the same transaction (continuations, compensations).</summary>
    public IReadOnlyList<NewJob> FollowUpJobs { get; init; } = [];
}

public enum CancelResult
{
    NotFound,
    /// <summary>The job had not started and is now cancelled.</summary>
    Cancelled,
    /// <summary>The job is running; its node will signal the token.</summary>
    Requested,
    /// <summary>The job had already finished.</summary>
    AlreadyFinished,
}

public sealed record RecurringJobSeed
{
    public required string Name { get; init; }
    public required string Cron { get; init; }
    public string? TimeZone { get; init; }
    public string? Payload { get; init; }
    public required DateTimeOffset Now { get; init; }
}

public sealed record RecurringJobUpdate
{
    public required string Name { get; init; }
    public string? Cron { get; init; }
    public string? TimeZone { get; init; }
    public bool? IsPaused { get; init; }

    /// <summary>Set on resume to the resume time, so occurrences missed while paused are not caught up.</summary>
    public DateTimeOffset? LastOccurrence { get; init; }

    public required DateTimeOffset Now { get; init; }
    public string? UpdatedBy { get; init; }
}

public sealed record JobQuery
{
    public string? JobName { get; init; }
    public IReadOnlyCollection<JobState>? States { get; init; }
    public string? Queue { get; init; }
    public string? RecurringJobName { get; init; }

    /// <summary>Only jobs whose <see cref="JobExecution.NodeId"/> (the node that claimed them last) is this one.</summary>
    public string? NodeId { get; init; }

    /// <summary>Only jobs due at or before this instant.</summary>
    public DateTimeOffset? DueAtOrBefore { get; init; }

    /// <summary>Only jobs created at or after this instant.</summary>
    public DateTimeOffset? CreatedAtOrAfter { get; init; }

    /// <summary>Only jobs created strictly before this instant.</summary>
    public DateTimeOffset? CreatedBefore { get; init; }

    /// <summary>Reverses the <see cref="IJobStorage.QueryJobsAsync"/> order: <see cref="JobExecution.CreatedAt"/> ascending, then id ascending.</summary>
    public bool OldestFirst { get; init; }
    public string? Cursor { get; init; }
    public int Limit { get; init; } = 50;
}

/// <summary>Filters for <see cref="IJobStorage.QueryAuditAsync"/>; every filter set must match (exact, case-sensitive).</summary>
public sealed record AuditQuery
{
    public string? Target { get; init; }
    public string? Actor { get; init; }

    /// <summary><c>code</c>, <c>dashboard</c> or <c>mcp</c>.</summary>
    public string? Source { get; init; }

    public string? Action { get; init; }

    /// <summary>Only entries at or after this instant.</summary>
    public DateTimeOffset? AtOrAfter { get; init; }

    /// <summary>Only entries strictly before this instant.</summary>
    public DateTimeOffset? Before { get; init; }

    public string? Cursor { get; init; }
    public int Limit { get; init; } = 50;
}

/// <summary>A page of results and the cursor of the next page (null on the last page).</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);
