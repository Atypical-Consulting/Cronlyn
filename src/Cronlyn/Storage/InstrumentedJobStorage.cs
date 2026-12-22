using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Storage;

/// <summary>
/// Times every storage call into <c>cronlyn.storage.duration</c>, and traces it as a <c>cronlyn.storage.&lt;operation&gt;</c> span when a trace is
/// current (a job's execution, a request): the polling loop, which runs with no current activity, makes no span.
/// A scoped storage (EF Core) runs its calls one at a time: they share the scope's DbContext, which runs one command at a time, and the
/// dashboard's sidebar and page load at once in one scope.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "SemaphoreSlim needs Dispose only once its AvailableWaitHandle is read; it never is.")]
internal sealed class InstrumentedJobStorage(IJobStorage inner, bool oneAtATime = false) : IJobStorage
{
    private readonly SemaphoreSlim? _turn = oneAtATime ? new(1, 1) : null;

    internal IJobStorage Inner { get; } = inner;

    /// <summary>Wraps every registered <see cref="IJobStorage"/> in this decorator, keeping its lifetime (EF Core's storage is scoped).</summary>
    internal static void Decorate(IServiceCollection services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType != typeof(IJobStorage) || descriptor.IsKeyedService)
            {
                continue;
            }

            services[i] = ServiceDescriptor.Describe(typeof(IJobStorage), sp => Wrap(descriptor, sp), descriptor.Lifetime);
        }
    }

    private static IJobStorage Wrap(ServiceDescriptor descriptor, IServiceProvider services)
    {
        var inner = descriptor.ImplementationInstance as IJobStorage
            ?? descriptor.ImplementationFactory?.Invoke(services) as IJobStorage
            ?? (IJobStorage)ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!);
        return inner is InstrumentedJobStorage ? inner : new InstrumentedJobStorage(inner, descriptor.Lifetime == ServiceLifetime.Scoped);
    }

    private async Task<T> RunAsync<T>(string operation, Func<Task<T>> call)
    {
        if (_turn is null)
        {
            return await TimeAsync(operation, call);
        }

        await _turn.WaitAsync();
        try
        {
            return await TimeAsync(operation, call);
        }
        finally
        {
            _turn.Release();
        }
    }

    private static async Task<T> TimeAsync<T>(string operation, Func<Task<T>> call)
    {
        var started = Stopwatch.GetTimestamp();
        using var activity = Activity.Current is null ? null : CronlynTelemetry.ActivitySource.StartActivity("cronlyn.storage." + operation, ActivityKind.Client);
        activity?.SetTag(CronlynTelemetry.StorageOperationTag, operation);
        string? error = null;
        try
        {
            return await call();
        }
        catch (Exception exception)
        {
            error = exception.GetType().FullName;
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", error);
            throw;
        }
        finally
        {
            var tags = new TagList { { CronlynTelemetry.StorageOperationTag, operation } };
            if (error is not null)
            {
                tags.Add("error.type", error);
            }

            CronlynTelemetry.StorageDurationHistogram.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        }
    }

    private async Task RunAsync(string operation, Func<Task> call) => await RunAsync(operation, async () =>
    {
        await call();
        return true;
    });

    public Task PingAsync(CancellationToken cancellationToken = default) => RunAsync("ping", () => Inner.PingAsync(cancellationToken));

    public Task<EnqueueResult> EnqueueAsync(NewJob job, CancellationToken cancellationToken = default) => RunAsync("enqueue", () => Inner.EnqueueAsync(job, cancellationToken));

    public Task<IReadOnlyList<EnqueueResult>> EnqueueBatchAsync(IReadOnlyList<NewJob> jobs, CancellationToken cancellationToken = default)
        => RunAsync("enqueue_batch", () => Inner.EnqueueBatchAsync(jobs, cancellationToken));

    public void Add(NewJob job) => Inner.Add(job); // reaches no database: nothing to time, no turn to take

    public Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken = default) => RunAsync("get_job", () => Inner.GetJobAsync(jobId, cancellationToken));

    public Task<IReadOnlyList<JobExecution>> GetJobsAsync(IReadOnlyCollection<JobId> jobIds, CancellationToken cancellationToken = default)
        => RunAsync("get_jobs", () => Inner.GetJobsAsync(jobIds, cancellationToken));

    /// <inheritdoc />
    public Task<IReadOnlyList<JobEvent>> ReadChangesAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken = default)
        => RunAsync("read_changes", () => Inner.ReadChangesAsync(since, limit, cancellationToken));

    public Task<IReadOnlyList<JobAttempt>> GetAttemptsAsync(JobId jobId, CancellationToken cancellationToken = default)
        => RunAsync("get_attempts", () => Inner.GetAttemptsAsync(jobId, cancellationToken));

    public Task<Page<JobExecution>> QueryJobsAsync(JobQuery query, CancellationToken cancellationToken = default) => RunAsync("query_jobs", () => Inner.QueryJobsAsync(query, cancellationToken));

    public Task<long> CountJobsAsync(JobQuery query, CancellationToken cancellationToken = default) => RunAsync("count_jobs", () => Inner.CountJobsAsync(query, cancellationToken));

    public Task<IReadOnlyList<QueueBacklog>> GetBacklogAsync(CancellationToken cancellationToken = default) => RunAsync("get_backlog", () => Inner.GetBacklogAsync(cancellationToken));

    public Task<bool> DeleteJobAsync(JobId jobId, CancellationToken cancellationToken = default) => RunAsync("delete_job", () => Inner.DeleteJobAsync(jobId, cancellationToken));

    public Task<int> PromoteDueJobsAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => RunAsync("promote_due_jobs", () => Inner.PromoteDueJobsAsync(now, cancellationToken));

    public Task<IReadOnlyList<JobId>> ExpireJobsAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => RunAsync("expire_jobs", () => Inner.ExpireJobsAsync(now, cancellationToken));

    public Task<JobLease?> TryAcquireAsync(AcquireRequest request, CancellationToken cancellationToken = default) => RunAsync("acquire", () => Inner.TryAcquireAsync(request, cancellationToken));

    public Task<IReadOnlyList<JobLease>> AcquireBatchAsync(AcquireRequest request, int maxJobs, CancellationToken cancellationToken = default)
        => RunAsync("acquire_batch", () => Inner.AcquireBatchAsync(request, maxJobs, cancellationToken));

    public Task<bool> CompleteAttemptAsync(JobLease lease, AttemptCompletion completion, CancellationToken cancellationToken = default)
        => RunAsync("complete_attempt", () => Inner.CompleteAttemptAsync(lease, completion, cancellationToken));

    public Task<CancelResult> RequestCancellationAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken = default)
        => RunAsync("request_cancellation", () => Inner.RequestCancellationAsync(jobId, now, cancellationToken));

    public Task<bool> ReplayAsync(JobId jobId, DateTimeOffset now, CancellationToken cancellationToken = default) => RunAsync("replay", () => Inner.ReplayAsync(jobId, now, cancellationToken));

    public Task<bool> UpdatePendingJobAsync(
        JobId jobId, DateTimeOffset? dueAt, string? payload, int payloadVersion, DateTimeOffset now, CancellationToken cancellationToken = default)
        => RunAsync("update_pending_job", () => Inner.UpdatePendingJobAsync(jobId, dueAt, payload, payloadVersion, now, cancellationToken));

    public Task<IReadOnlyList<JobId>> HeartbeatAsync(NodeInfo node, DateTimeOffset now, CancellationToken cancellationToken = default)
        => RunAsync("heartbeat", () => Inner.HeartbeatAsync(node, now, cancellationToken));

    public Task<IReadOnlyDictionary<string, DateTimeOffset>> GetHeartbeatsAsync(CancellationToken cancellationToken = default)
        => RunAsync("get_heartbeats", () => Inner.GetHeartbeatsAsync(cancellationToken));

    public Task<IReadOnlyList<JobId>> MarkDeadNodesAsync(IReadOnlyDictionary<string, DateTimeOffset> silent, DateTimeOffset now, CancellationToken cancellationToken = default)
        => RunAsync("mark_dead_nodes", () => Inner.MarkDeadNodesAsync(silent, now, cancellationToken));

    public Task StopNodeAsync(string nodeId, DateTimeOffset now, CancellationToken cancellationToken = default) => RunAsync("stop_node", () => Inner.StopNodeAsync(nodeId, now, cancellationToken));

    public Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken = default) => RunAsync("get_nodes", () => Inner.GetNodesAsync(cancellationToken));

    public Task<RecurringJob?> GetRecurringJobAsync(string name, CancellationToken cancellationToken = default)
        => RunAsync("get_recurring_job", () => Inner.GetRecurringJobAsync(name, cancellationToken));

    public Task<Page<RecurringJob>> QueryRecurringJobsAsync(string? jobName, string? cursor, int limit, CancellationToken cancellationToken = default)
        => RunAsync("query_recurring_jobs", () => Inner.QueryRecurringJobsAsync(jobName, cursor, limit, cancellationToken));

    public Task<IReadOnlyList<RecurringJob>> GetDueRecurringJobsAsync(
        DateTimeOffset now, DateTimeOffset staleBefore, IReadOnlyCollection<string> jobNames, int limit, CancellationToken cancellationToken = default)
        => RunAsync("get_due_recurring_jobs", () => Inner.GetDueRecurringJobsAsync(now, staleBefore, jobNames, limit, cancellationToken));

    public Task<bool> SaveRecurringJobAsync(RecurringJobWrite write, CancellationToken cancellationToken = default)
        => RunAsync("save_recurring_job", () => Inner.SaveRecurringJobAsync(write, cancellationToken));

    public Task<bool> TryAdvanceRecurringJobAsync(RecurringJobAdvance advance, CancellationToken cancellationToken = default)
        => RunAsync("advance_recurring_job", () => Inner.TryAdvanceRecurringJobAsync(advance, cancellationToken));

    public Task<bool> RemoveRecurringJobAsync(string name, long? expectedRevision, CancellationToken cancellationToken = default)
        => RunAsync("remove_recurring_job", () => Inner.RemoveRecurringJobAsync(name, expectedRevision, cancellationToken));

    public Task AppendLogsAsync(IReadOnlyList<ExecutionLogEntry> entries, CancellationToken cancellationToken = default) => RunAsync("append_logs", () => Inner.AppendLogsAsync(entries, cancellationToken));

    public Task<IReadOnlyList<ExecutionLogEntry>> GetLogsAsync(JobId jobId, int? attempt = null, CancellationToken cancellationToken = default)
        => RunAsync("get_logs", () => Inner.GetLogsAsync(jobId, attempt, cancellationToken));

    public Task SetProgressAsync(JobId jobId, int percent, CancellationToken cancellationToken = default) => RunAsync("set_progress", () => Inner.SetProgressAsync(jobId, percent, cancellationToken));

    public Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken = default) => RunAsync("append_audit", () => Inner.AppendAuditAsync(entry, cancellationToken));

    public Task<Page<AuditEntry>> QueryAuditAsync(AuditQuery query, CancellationToken cancellationToken = default) => RunAsync("query_audit", () => Inner.QueryAuditAsync(query, cancellationToken));

    public Task SaveApprovalAsync(ApprovalRequest approval, CancellationToken cancellationToken = default) => RunAsync("save_approval", () => Inner.SaveApprovalAsync(approval, cancellationToken));

    public Task<ApprovalRequest?> GetApprovalAsync(long id, CancellationToken cancellationToken = default) => RunAsync("get_approval", () => Inner.GetApprovalAsync(id, cancellationToken));

    public Task<Page<ApprovalRequest>> QueryApprovalsAsync(ApprovalQuery query, CancellationToken cancellationToken = default)
        => RunAsync("query_approvals", () => Inner.QueryApprovalsAsync(query, cancellationToken));

    public Task<string?> GetValueAsync(string scope, string key, CancellationToken cancellationToken = default) => RunAsync("get_value", () => Inner.GetValueAsync(scope, key, cancellationToken));

    public Task SetValueAsync(string scope, string key, string value, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default)
        => RunAsync("set_value", () => Inner.SetValueAsync(scope, key, value, expiresAt, cancellationToken));

    public Task<long> IncrementCounterAsync(string key, long delta, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
        => RunAsync("increment_counter", () => Inner.IncrementCounterAsync(key, delta, expiresAt, cancellationToken));

    public Task<int> PurgeFinishedJobsAsync(DateTimeOffset finishedBefore, IReadOnlyCollection<JobState> states, IReadOnlyCollection<string>? onlyJobNames, IReadOnlyCollection<string>? exceptJobNames, CancellationToken cancellationToken = default)
        => RunAsync("purge_finished_jobs", () => Inner.PurgeFinishedJobsAsync(finishedBefore, states, onlyJobNames, exceptJobNames, cancellationToken));
}
