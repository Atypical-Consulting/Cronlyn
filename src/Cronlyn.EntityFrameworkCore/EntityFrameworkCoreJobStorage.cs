using Cronlyn.Storage;
using Microsoft.EntityFrameworkCore;

namespace Cronlyn.EntityFrameworkCore;

/// <summary>The EF Core provider. Skeleton: the STORAGE work package implements it.</summary>
internal sealed class EntityFrameworkCoreJobStorage<TContext>(TContext db) : IJobStorage
    where TContext : DbContext
{
    internal TContext Db { get; } = db;

    public Task PingAsync(CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<EnqueueResult> EnqueueAsync(NewJob job, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<IReadOnlyList<JobAttempt>> GetAttemptsAsync(JobId jobId, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<Page<JobExecution>> QueryJobsAsync(JobQuery query, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<long> CountJobsAsync(JobQuery query, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<bool> DeleteJobAsync(JobId jobId, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<int> PromoteDueJobsAsync(DateTimeOffset now, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<IReadOnlyList<JobId>> ExpireJobsAsync(DateTimeOffset now, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<JobLease?> TryAcquireAsync(AcquireRequest request, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<bool> CompleteAttemptAsync(JobLease lease, AttemptCompletion completion, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<CancelResult> RequestCancellationAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<bool> ReplayAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<IReadOnlyList<JobId>> HeartbeatAsync(NodeInfo node, DateTimeOffset now, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<IReadOnlyList<JobId>> MarkDeadNodesAsync(DateTimeOffset silentSince, DateTimeOffset now, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task StopNodeAsync(string nodeId, DateTimeOffset now, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<RecurringJob> SeedRecurringJobAsync(RecurringJobSeed seed, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<RecurringJob?> GetRecurringJobAsync(string name, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<IReadOnlyList<RecurringJob>> GetRecurringJobsAsync(CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<bool> UpdateRecurringJobAsync(RecurringJobUpdate update, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<bool> TryAdvanceRecurringJobAsync(string name, DateTimeOffset? expectedLastOccurrence, DateTimeOffset occurrence, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<IReadOnlyList<string>> RemoveRecurringJobsExceptAsync(IReadOnlyCollection<string> keep, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task AppendLogsAsync(IReadOnlyList<ExecutionLogEntry> entries, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<IReadOnlyList<ExecutionLogEntry>> GetLogsAsync(JobId jobId, int? attempt, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task SetProgressAsync(JobId jobId, int percent, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<Page<AuditEntry>> QueryAuditAsync(AuditQuery query, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<string?> GetValueAsync(string scope, string key, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task SetValueAsync(string scope, string key, string value, DateTimeOffset? expiresAt, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<long> IncrementCounterAsync(string key, long delta, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public Task<int> PurgeFinishedJobsAsync(DateTimeOffset finishedBefore, IReadOnlyCollection<JobState> states, CancellationToken cancellationToken)
        => throw new NotImplementedException();
}
