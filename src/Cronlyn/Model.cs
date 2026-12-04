using Microsoft.Extensions.Logging;

namespace Cronlyn;

public enum JobState
{
    /// <summary>Waiting for its time, or for its next retry.</summary>
    Scheduled,
    /// <summary>Due, waiting for a worker.</summary>
    Enqueued,
    Running,
    Succeeded,
    /// <summary>Not run: an overlapping cron occurrence, or a middleware skipped it.</summary>
    Skipped,
    /// <summary>Not run: it waited longer than its time-to-live.</summary>
    Expired,
    Cancelled,
    /// <summary>Failed for good; can be replayed.</summary>
    DeadLettered,
}

/// <summary>The outcome of one attempt. <see cref="TimedOut"/> is an attempt outcome, not a job state.</summary>
public enum AttemptOutcome
{
    Succeeded,
    Failed,
    TimedOut,
    Cancelled,
    Skipped,
    /// <summary>Released by a stopping or dead node; does not count toward the retry policy.</summary>
    Released,
    /// <summary>Held back by a provider rate limit (HTTP 429) or a Cronlyn limit; does not count toward the retry policy.</summary>
    Throttled,
}

public enum MisfirePolicy
{
    Skip,
    RunOnce,
    RunAll,
}

public enum OverlapPolicy
{
    Skip,
    Allow,
}

public enum NodeStatus
{
    Active,
    Stopped,
    Dead,
}

/// <summary>One execution of a job (one row in storage), with its current state. Its attempts are read separately.</summary>
public sealed record JobExecution
{
    public required JobId Id { get; init; }
    public required string JobName { get; init; }
    public required JobState State { get; init; }
    public string Queue { get; init; } = "default";

    /// <summary>The payload as JSON, at <see cref="PayloadVersion"/>.</summary>
    public string? Payload { get; init; }

    public int PayloadVersion { get; init; } = 1;
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the job is due (first run or next retry).</summary>
    public DateTimeOffset DueAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>The number of attempts started so far (the current attempt while running).</summary>
    public int Attempt { get; init; }

    /// <summary>The value of <see cref="Attempt"/> when the current retry budget began (0, or the attempt count at the last replay).</summary>
    public int RetryBudgetStart { get; init; }

    public string? NodeId { get; init; }
    public bool CancelRequested { get; init; }
    public string? IdempotencyKey { get; init; }

    /// <summary>Unique key of a recurring occurrence (for example <c>nightly-report@2026-12-05T01:00:00Z</c>).</summary>
    public string? OccurrenceKey { get; init; }

    public string? RecurringJobName { get; init; }
    public string? ConcurrencyKey { get; init; }
    public IReadOnlyList<string> RequiredRoles { get; init; } = [];

    /// <summary>The job result as JSON, for <see cref="IJob{TPayload, TResult}"/>.</summary>
    public string? Result { get; init; }

    /// <summary>The Cronlyn error code of the last failure, for example <c>CRN-PAYLOAD-NO-MIGRATION</c>.</summary>
    public string? ErrorCode { get; init; }

    public int? Progress { get; init; }

    /// <summary>Free-form metadata: trace parent, chain continuations, LLM usage, workflow ids.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

public sealed record JobAttempt
{
    public required JobId JobId { get; init; }
    public required int Number { get; init; }
    public string? NodeId { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public AttemptOutcome? Outcome { get; init; }

    /// <summary>False for released and throttled attempts.</summary>
    public bool CountsTowardRetries { get; init; } = true;

    public string? ExceptionType { get; init; }
    public string? ExceptionMessage { get; init; }
    public string? ExceptionDetails { get; init; }
    public string? ErrorCode { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>A recurring job. Its id is its job name.</summary>
public sealed record RecurringJob
{
    public required string Name { get; init; }
    public required string Cron { get; init; }

    /// <summary>IANA time zone id; UTC when null.</summary>
    public string? TimeZone { get; init; }

    public string? Payload { get; init; }

    /// <summary>The schedule written in code when it was last seeded. A runtime change is kept until this changes.</summary>
    public string? CodeCron { get; init; }

    public string? CodeTimeZone { get; init; }
    public bool IsPaused { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>The last occurrence for which an execution was created (or skipped); the next one is strictly after it.</summary>
    public DateTimeOffset? LastOccurrence { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }
    public string? UpdatedBy { get; init; }
}

public sealed record NodeInfo
{
    public required string NodeId { get; init; }
    public IReadOnlyList<string> Roles { get; init; } = [];
    public NodeStatus Status { get; init; } = NodeStatus.Active;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset LastHeartbeatAt { get; init; }
}

public sealed record AuditEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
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

    public string? Result { get; init; }
    public bool Succeeded { get; init; } = true;
}

public sealed record ExecutionLogEntry
{
    public required JobId JobId { get; init; }
    public required int Attempt { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public LogLevel Level { get; init; } = LogLevel.Information;
    public string? Category { get; init; }
    public required string Message { get; init; }
    public string? Exception { get; init; }
}
