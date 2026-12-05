using Microsoft.Extensions.Logging;

namespace Cronlyn.EntityFrameworkCore;

// The Cronlyn tables. Instants are stored as UTC ticks (bigint): every provider compares and orders them the same way
// (SQLite cannot compare DateTimeOffset, Npgsql only takes UTC offsets, MySQL truncates precision).

internal sealed class JobRow
{
    /// <summary><see cref="JobId"/> in "N" format: 32 lowercase hex digits, time-ordered (Guid v7).</summary>
    public string Id { get; set; } = "";
    public string JobName { get; set; } = "";
    public JobState State { get; set; }
    public string Queue { get; set; } = "default";
    public string? Payload { get; set; }
    public int PayloadVersion { get; set; }
    public long CreatedAt { get; set; }
    public long DueAt { get; set; }
    public long? ExpiresAt { get; set; }
    public long? StartedAt { get; set; }
    public long? FinishedAt { get; set; }
    public int Attempt { get; set; }
    public int RetryBudgetStart { get; set; }
    public string? NodeId { get; set; }
    public bool CancelRequested { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? OccurrenceKey { get; set; }
    public string? RecurringJobName { get; set; }
    public string? ConcurrencyKey { get; set; }
    public string? Tenant { get; set; }

    /// <summary>The overlap policy the job was enqueued with; <c>BufferOne</c> and <c>CancelPrevious</c> make it wait for its recurring job's running one.</summary>
    public OverlapPolicy? Overlap { get; set; }

    /// <summary>JSON array.</summary>
    public string RequiredRoles { get; set; } = "[]";
    public string? Result { get; set; }
    public string? ErrorCode { get; set; }
    public int? Progress { get; set; }

    /// <summary>JSON object.</summary>
    public string Metadata { get; set; } = "{}";

    /// <summary>JSON object, read with the job; searches by tag go through <see cref="TagRow"/>.</summary>
    public string Tags { get; set; } = "{}";
}

/// <summary>One row per tag of a job: what tag searches read, through the (Key, Value, JobId) index.</summary>
internal sealed class TagRow
{
    public string JobId { get; set; } = "";
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

internal sealed class AttemptRow
{
    public string JobId { get; set; } = "";
    public int Number { get; set; }
    public string? NodeId { get; set; }
    public long StartedAt { get; set; }
    public long? FinishedAt { get; set; }
    public AttemptOutcome? Outcome { get; set; }
    public bool CountsTowardRetries { get; set; } = true;
    public string? ExceptionType { get; set; }
    public string? ExceptionMessage { get; set; }
    public string? ExceptionDetails { get; set; }
    public string? ErrorCode { get; set; }
    public string Metadata { get; set; } = "{}";
}

/// <summary>One row per (job name, idempotency key): the job that currently owns the key. Its primary key serializes concurrent enqueues.</summary>
internal sealed class IdempotencyRow
{
    public string JobName { get; set; } = "";
    public string Key { get; set; } = "";
    public string JobId { get; set; } = "";
    public long CreatedAt { get; set; }
}

internal sealed class NodeRow
{
    public string NodeId { get; set; } = "";
    public string Roles { get; set; } = "[]";
    public string? Queues { get; set; }
    public NodeStatus Status { get; set; }
    public long StartedAt { get; set; }
    public long LastHeartbeatAt { get; set; }
}

/// <summary>
/// A recurring job. A row written by 0.1 has no <see cref="Schedule"/> (nor <see cref="JobName"/>): it is read from the legacy columns
/// <see cref="Cron"/>, <see cref="TimeZone"/>, <see cref="CodeCron"/> and <see cref="CodeTimeZone"/>, and converted by its next write.
/// </summary>
internal sealed class RecurringJobRow
{
    public string Name { get; set; } = "";
    public string? JobName { get; set; }

    /// <summary>The <see cref="RecurringSchedule"/> as JSON (the core's source-generated serializer).</summary>
    public string? Schedule { get; set; }
    public string? Payload { get; set; }
    public RecurringJobSource Source { get; set; }
    public string? SeedFingerprint { get; set; }
    public bool IsPaused { get; set; }
    public string? PauseReason { get; set; }
    public string? PausedBy { get; set; }
    public long? PausedAt { get; set; }
    public long CreatedAt { get; set; }
    public long? LastOccurrence { get; set; }
    public long? NextDueAt { get; set; }
    public long? PendingOccurrence { get; set; }
    public long? PendingSince { get; set; }
    public int OccurrenceCount { get; set; }

    /// <summary>0 on a 0.1 row, read as 1.</summary>
    public long Revision { get; set; }
    public long UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }

    // ponytail: the 0.1 columns, read when Schedule is null and nulled by every write; drop them in 0.3.
    public string? Cron { get; set; }
    public string? TimeZone { get; set; }
    public string? CodeCron { get; set; }
    public string? CodeTimeZone { get; set; }
}

internal sealed class LogRow
{
    /// <summary>Identity: the insertion order, which is the order logs are read back in.</summary>
    public long Id { get; set; }
    public string JobId { get; set; } = "";
    public int Attempt { get; set; }
    public long Timestamp { get; set; }
    public LogLevel Level { get; set; }
    public string? Category { get; set; }
    public string Message { get; set; } = "";
    public string? Exception { get; set; }
}

internal sealed class AuditRow
{
    public string Id { get; set; } = "";
    public long Timestamp { get; set; }
    public string Actor { get; set; } = "";
    public string Source { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Target { get; set; }
    public string? Arguments { get; set; }
    public string? Result { get; set; }
    public bool Succeeded { get; set; }
}

internal sealed class ValueRow
{
    public string Scope { get; set; } = "";
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public long? ExpiresAt { get; set; }
}

/// <summary>An approval request: the request as JSON, and its state in a column for the state filter.</summary>
internal sealed class ApprovalRow
{
    public long Id { get; set; }
    public int State { get; set; }
    public string Json { get; set; } = "";
}

internal sealed class CounterRow
{
    public string Key { get; set; } = "";
    public long Value { get; set; }
    public long ExpiresAt { get; set; }
}

/// <summary>
/// One row per (queue, tenant) once the queue held a job with a tenant, plus the row of tenant "" (the jobs without one): the claim turn that
/// served the tenant last. Claims in a queue with rows go round-robin, the lowest turn first.
/// </summary>
internal sealed class TenantRow
{
    public string Queue { get; set; } = "";
    public string Tenant { get; set; } = "";
    public long Turn { get; set; }
}

/// <summary>
/// One row per job name with a concurrency limit, and per recurring job with jobs enqueued with <c>BufferOne</c> or <c>CancelPrevious</c>
/// (created by its first claim), locked by the node claiming jobs of that name or recurring job.
/// </summary>
internal sealed class LockRow
{
    public string Name { get; set; } = "";
    public long Version { get; set; }
}
