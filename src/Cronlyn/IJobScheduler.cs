using System.Text.Json;

namespace Cronlyn;

/// <summary>Enqueues, schedules and manages jobs. Registered as a scoped service: with the EF Core provider it joins the scope's DbContext transaction.</summary>
public interface IJobScheduler
{
    /// <summary>The jobs registered in code.</summary>
    JobRegistry Registry { get; }

    /// <summary>Stores the job and returns its id; it runs as soon as a worker is free.</summary>
    /// <remarks>The payload is an <see cref="object"/> because C# cannot infer it from <typeparamref name="TJob"/>. Analyzer CRN031 checks it at compile time and Cronlyn checks it again at runtime.</remarks>
    Task<JobId> EnqueueAsync<TJob>(object payload, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class;

    /// <summary>Enqueues a job that takes no payload (<see cref="IJob"/>).</summary>
    Task<JobId> EnqueueAsync<TJob>(EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob;

    /// <summary>Enqueues a job by name with a JSON payload (MCP, dashboard, tests).</summary>
    Task<JobId> EnqueueAsync(string jobName, JsonElement? payload = null, EnqueueOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Runs the job once <paramref name="delay"/> has elapsed. Its state is <see cref="JobState.Scheduled"/> until then.</summary>
    Task<JobId> ScheduleAsync<TJob>(object payload, TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class;

    /// <summary>Runs the job at <paramref name="runAt"/>, never before.</summary>
    Task<JobId> ScheduleAsync<TJob>(object payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class;

    /// <summary>Schedules a job by name with a JSON payload.</summary>
    Task<JobId> ScheduleAsync(string jobName, JsonElement? payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Gives a registered job type a recurring schedule at runtime (MCP <c>schedule_job</c> with a cron). Recorded in the audit log.</summary>
    Task ScheduleRecurringAsync(string jobName, string cron, string? timeZone = null, JsonElement? payload = null, CancellationToken cancellationToken = default);

    /// <summary>No new execution is created until the recurring job is resumed.</summary>
    Task PauseRecurringAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Occurrences resume from the next one due; those missed while paused are not caught up.</summary>
    Task ResumeRecurringAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Starts an execution now; the next scheduled run does not move.</summary>
    Task<JobId> TriggerRecurringAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Changes the schedule from the next occurrence on. Kept across restarts until the schedule in code changes.</summary>
    Task UpdateRecurringAsync(string name, string? cron = null, string? timeZone = null, CancellationToken cancellationToken = default);

    /// <summary>The next occurrences of a recurring job, in the schedule's local time.</summary>
    Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string name, int count = 5, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates one execution per occurrence of the recurring job in [<paramref name="first"/>, <paramref name="last"/>], both in the past, at most
    /// 1000. Each is keyed by its occurrence, like the runs a node creates, so an occurrence that already has an execution gets no second one,
    /// and a second backfill of the same range creates nothing. The job's holiday dates are skipped as usual. With <paramref name="dryRun"/>,
    /// nothing is created. Recorded in the audit log, unless <paramref name="dryRun"/>.
    /// </summary>
    /// <exception cref="CronlynException"><c>CRN-BACKFILL-RANGE</c>: the range ends in the future or before it starts, or has more than 1000 occurrences.</exception>
    Task<BackfillResult> BackfillAsync(string name, DateTimeOffset first, DateTimeOffset last, bool dryRun = false, CancellationToken cancellationToken = default);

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

    /// <summary>No job of the queue starts until it is resumed, on any node; running jobs finish, and jobs can still be enqueued in it. Recorded in the audit log.</summary>
    Task PauseQueueAsync(string queue, CancellationToken cancellationToken = default);

    /// <summary>The queue's waiting jobs start again, in their usual order. Recorded in the audit log.</summary>
    Task ResumeQueueAsync(string queue, CancellationToken cancellationToken = default);

    /// <summary>The queues this application knows (<see cref="CronlynBuilder.Queues"/>, the queues of its jobs and <c>default</c>), in priority order, and whether each is paused.</summary>
    Task<IReadOnlyList<QueueStatus>> GetQueuesAsync(CancellationToken cancellationToken = default);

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
    /// Replays every dead-lettered job that matches <paramref name="filter"/>, each as <see cref="RetryAsync"/> does (a fresh retry budget, one
    /// <c>retry</c> audit entry per job). Returns how many were replayed; a job replayed meanwhile by someone else is skipped.
    /// </summary>
    Task<int> RetryManyAsync(RetryFilter filter, CancellationToken cancellationToken = default);

    /// <summary>Deletes a job and its attempts, logs and stored values.</summary>
    Task<bool> DeleteAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>The job with this id, with its current state, or null when it does not exist (never created, or deleted).</summary>
    Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken = default);

    /// <summary>The executions of a job name, oldest first.</summary>
    Task<IReadOnlyList<JobExecution>> GetExecutionsAsync(string jobName, CancellationToken cancellationToken = default);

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
    /// staying as it was; once it has started, this call creates a new job.
    /// </summary>
    public bool Debounce { get; init; }

    /// <summary>
    /// The tenant the job runs for. The workers of a queue are shared round-robin between the tenants with waiting jobs, so one tenant's
    /// burst cannot hold back the others; jobs without a tenant share one turn. Null: no tenant.
    /// </summary>
    public string? Tenant { get; init; }
}

/// <summary>Which dead-lettered jobs <see cref="IJobScheduler.RetryManyAsync"/> replays. Every filter set must match; an empty filter matches every dead-lettered job.</summary>
public sealed record RetryFilter
{
    /// <summary>Only jobs with this exact name.</summary>
    public string? JobName { get; init; }

    /// <summary>Only jobs in this exact queue.</summary>
    public string? Queue { get; init; }

    /// <summary>Only jobs created at or after this instant.</summary>
    public DateTimeOffset? CreatedAtOrAfter { get; init; }

    /// <summary>Only jobs created strictly before this instant.</summary>
    public DateTimeOffset? CreatedBefore { get; init; }
}

/// <summary>The outcome of <see cref="IJobScheduler.BackfillAsync"/>.</summary>
/// <param name="Occurrences">Every occurrence of the range, oldest first.</param>
/// <param name="Created">How many executions were created: occurrences that already had one are not counted; 0 for a dry run.</param>
public sealed record BackfillResult(IReadOnlyList<DateTimeOffset> Occurrences, int Created);

/// <summary>A queue and whether it is paused (<see cref="IJobScheduler.PauseQueueAsync"/>).</summary>
/// <param name="Name">The queue's name.</param>
/// <param name="IsPaused">True while paused: none of its jobs starts.</param>
public sealed record QueueStatus(string Name, bool IsPaused);

/// <summary>Who performs the actions of the current DI scope, for the audit log. The dashboard and the MCP server set it from the authenticated user.</summary>
public sealed class CronlynActor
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
