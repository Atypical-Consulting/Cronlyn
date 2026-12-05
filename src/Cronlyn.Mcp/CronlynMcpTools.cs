using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cronlyn.Remote;
using ModelContextProtocol.Server;

namespace Cronlyn.Mcp;

/// <summary>
/// The MCP tools: each one is a <see cref="RemoteOperations"/> call, which the HTTP API makes too. Permissions, rules, the change cap,
/// approvals, error results and the audit log are applied around every call by <see cref="CronlynMcpExtensions.AddMcp"/>.
/// </summary>
[McpServerToolType]
[SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "approvalRequestId is part of the tool schemas; the approval filter reads it from the call arguments.")]
internal sealed class CronlynMcpTools(RemoteOperations operations)
{
    private const int PageSize = RemoteOperations.PageSize;
    private const string ApprovalId = "The id of an approved approval request, when the operator's policy requires approval for this tool.";
    private const string DryRun = "Validate only; nothing changes.";

    internal static JsonSerializerOptions SerializerOptions { get; } = new(ModelContextProtocol.McpJsonUtilities.DefaultOptions)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [McpServerTool(Name = McpToolNames.ListJobs, ReadOnly = true, UseStructuredContent = true)]
    [Description("Lists jobs, newest first, at most 50 per page, with the time of each job's state (next run when waiting, start and node when running, finish when finished). Filters combine. Pass the returned cursor to get the next page.")]
    public Task<JobListPage> ListJobsAsync(
        [Description("Only jobs of this job name.")] string? jobName = null,
        [Description("Only jobs in this state.")] JobState? state = null,
        [Description("Only jobs in this queue.")] string? queue = null,
        [Description("Only jobs run (or running) on this node.")] string? nodeId = null,
        [Description("Only the executions of this recurring job.")] string? recurringJobName = null,
        [Description(TagsFilterDescription)] Dictionary<string, string>? tags = null,
        [Description("Only jobs created at or after this instant.")] DateTimeOffset? createdAtOrAfter = null,
        [Description("Only jobs created before this instant.")] DateTimeOffset? createdBefore = null,
        [Description("The cursor of the page to read, from a previous call.")] string? cursor = null,
        [Description("Items per page, 1 to 50.")] int limit = PageSize,
        CancellationToken cancellationToken = default)
        => operations.ListJobsAsync(Filter(jobName, state, queue, nodeId, recurringJobName, tags, createdAtOrAfter, createdBefore), cursor, limit, PageSize, cancellationToken);

    [McpServerTool(Name = McpToolNames.GetJob, ReadOnly = true, UseStructuredContent = true)]
    [Description("One job in full: state, tags, attempts (each with its run report: summary and metrics), schedule, result. With waitSeconds (at most 60), answers once the job has finished, or when the wait is over, with the job as it is then.")]
    public Task<JobDetails> GetJobAsync(
        [Description("The job id.")] string jobId,
        [Description("Wait up to this many seconds (at most 60) for the job to finish.")] int waitSeconds = 0,
        CancellationToken cancellationToken = default)
        => operations.GetJobAsync(jobId, waitSeconds, cancellationToken);

    [McpServerTool(Name = McpToolNames.GetExecutionLogs, ReadOnly = true, UseStructuredContent = true)]
    [Description("The log lines of a job's executions, oldest first, secrets redacted, at most 50 per page. Pass the returned cursor to get the next page.")]
    public Task<ExecutionLogs> GetExecutionLogsAsync(
        [Description("The job id.")] string jobId,
        [Description("Only the lines of this attempt.")] int? attempt = null,
        [Description("The cursor of the page to read, from a previous call.")] string? cursor = null,
        [Description("Lines per page, 1 to 50.")] int limit = PageSize,
        CancellationToken cancellationToken = default)
        => operations.GetExecutionLogsAsync(jobId, attempt, cursor, limit, cancellationToken);

    [McpServerTool(Name = McpToolNames.ExplainFailure, ReadOnly = true, UseStructuredContent = true)]
    [Description("A short explanation of why a job failed: summary, probable cause, suggested fixes, and the attempts and log lines it is based on.")]
    public Task<FailureExplanation> ExplainFailureAsync([Description("The job id.")] string jobId, CancellationToken cancellationToken = default)
        => operations.ExplainFailureAsync(jobId, cancellationToken);

    [McpServerTool(Name = McpToolNames.DiagnoseJob, ReadOnly = true, UseStructuredContent = true)]
    [Description("Why a job has not run, or does not run yet: paused (with the reason), queue paused, missed occurrence, overlap or holiday skip, no live node with its role or queue, concurrency or rate limit, LLM limits, expiry, not due. Pass jobName, or jobId for one execution.")]
    public Task<DiagnosisResult> DiagnoseJobAsync(
        [Description("The job's name.")] string? jobName = null,
        [Description("One execution's id, instead of jobName.")] string? jobId = null,
        CancellationToken cancellationToken = default)
        => operations.DiagnoseAsync(jobName, jobId, cancellationToken);

    [McpServerTool(Name = McpToolNames.ListJobTypes, ReadOnly = true, UseStructuredContent = true)]
    [Description("The job types this app registers: name, queue, whether agents may schedule it (exposed), the JSON schema of its payload, and its recurring schedules with their next run, last occurrence and pause (by whom, since when, why).")]
    public Task<JobTypeList> ListJobTypesAsync(CancellationToken cancellationToken = default) => operations.ListJobTypesAsync(cancellationToken);

    [McpServerTool(Name = McpToolNames.ListQueues, ReadOnly = true, UseStructuredContent = true)]
    [Description("The queues, highest priority first: how many jobs wait in each, and whether it is paused, by whom, since when and why.")]
    public Task<QueueList> ListQueuesAsync(CancellationToken cancellationToken = default) => operations.ListQueuesAsync(cancellationToken);

    [McpServerTool(Name = McpToolNames.ListNodes, ReadOnly = true, UseStructuredContent = true)]
    [Description("The nodes: status, roles, the queues each claims (null: every queue), start time, last heartbeat and how many jobs each runs.")]
    public Task<NodeList> ListNodesAsync(CancellationToken cancellationToken = default) => operations.ListNodesAsync(cancellationToken);

    [McpServerTool(Name = McpToolNames.GetHealth, ReadOnly = true, UseStructuredContent = true)]
    [Description("What needs attention, most serious first (no live node, dead-lettered jobs, pauses, dead nodes, jobs without a recent success), and an overall status: Healthy, Degraded or Unhealthy.")]
    public Task<HealthResult> GetHealthAsync(CancellationToken cancellationToken = default) => operations.GetHealthAsync(cancellationToken);

    [McpServerTool(Name = McpToolNames.ListApprovals, ReadOnly = true, UseStructuredContent = true)]
    [Description("Approval requests, newest first, at most 50 per page: agents' destructive calls and workflow approval steps waiting for a human. Each has a link to its dashboard page, relative to the dashboard's path. Pass the returned cursor to get the next page.")]
    public Task<ApprovalList> ListApprovalsAsync(
        [Description("Only requests in this state. Pending by default.")] ApprovalState state = ApprovalState.Pending,
        [Description("The cursor of the page to read, from a previous call.")] string? cursor = null,
        CancellationToken cancellationToken = default)
        => operations.ListApprovalsAsync(state, cursor, cancellationToken);

    [McpServerTool(Name = McpToolNames.ListRecurringJobs, ReadOnly = true, UseStructuredContent = true)]
    [Description("Lists the recurring jobs, ordered by name, at most 50 per page: each with its job type, schedule, source (Code, Configuration or Runtime), next due time (null once it has ended), last occurrence and pause with its reason. Pass the returned cursor to get the next page.")]
    public Task<RecurringJobList> ListRecurringJobsAsync(
        [Description("Only the recurring jobs of this job type.")] string? jobName = null,
        [Description("The cursor of the page to read, from a previous call.")] string? cursor = null,
        CancellationToken cancellationToken = default)
        => operations.ListRecurringJobsAsync(jobName, cursor, PageSize, PageSize, cancellationToken);

    [McpServerTool(Name = McpToolNames.RemoveRecurringJob, Destructive = true, UseStructuredContent = true)]
    [Description("Removes a recurring job added at runtime; its executions stay. One declared in code or configuration is refused with CRN-RECURRING-DECLARED (pause it instead). dryRun=true changes nothing and returns the validation result.")]
    public Task<ActionResult> RemoveRecurringJobAsync(
        [Description("The recurring job's name.")] string name,
        [Description(DryRun)] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.RemoveRecurringJobAsync(name, dryRun, cancellationToken);

    [McpServerTool(Name = McpToolNames.ScheduleJob, UseStructuredContent = true)]
    [Description("Enqueues, delays or schedules an exposed job type, with optional tags, or creates or replaces a recurring job of it. Give at most one of schedule, runAt and delaySeconds; none enqueues it now. A schedule answers created, updated or unchanged. dryRun=true changes nothing and returns the validation result and, for a schedule, its next 5 occurrences with its calendars applied.")]
    public Task<ScheduleJobResult> ScheduleJobAsync(
        [Description("The job type (its registered name).")] string jobName,
        [Description("The payload, as JSON.")] JsonElement? payload = null,
        [Description("A recurring schedule, as JSON: cron (5 fields, or 6 with seconds first) or interval (\"hh:mm:ss\", \"d.hh:mm:ss\"), and optionally afterCompletion, timeZone (IANA), startAt, endAt, maxOccurrences, skipOn and postponeOn (calendar names). Unknown members are refused.")] JsonElement? schedule = null,
        [Description("The recurring job's name, unique across job types; the job type's name by default. Only with a schedule.")] string? recurringJobName = null,
        [Description("Run once at this instant.")] DateTimeOffset? runAt = null,
        [Description("Run once after this many seconds.")] int? delaySeconds = null,
        [Description("A one-off run due at a time this calendar blocks is recorded skipped.")] string? skipOn = null,
        [Description("A one-off run due at a time this calendar blocks is postponed to the next time it allows.")] string? postponeOn = null,
        [Description("Tags to find the job again, for example {\"order\": \"981\"}: at most 20, visible to every reader, never secrets. Not with a schedule.")] Dictionary<string, string>? tags = null,
        [Description("Validate and simulate only; nothing is scheduled.")] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.ScheduleJobAsync(
            jobName, payload, schedule, recurringJobName, runAt, delaySeconds, dryRun,
            tags is { Count: > 0 } || skipOn is not null || postponeOn is not null
                ? new EnqueueOptions { Tags = tags is { Count: > 0 } ? tags : null, SkipOn = skipOn, PostponeOn = postponeOn }
                : null,
            cancellationToken);

    [McpServerTool(Name = McpToolNames.UpdateJob, Idempotent = true, UseStructuredContent = true)]
    [Description("Moves a job that has not started (runAt; a time in the past makes it due now) and/or replaces its payload, for an exposed job type only (CRN-JOB-NOT-EXPOSED). A job that has started is refused with CRN-JOB-STATE. dryRun=true changes nothing and returns the validation result and the due time it would have.")]
    public Task<UpdateJobResult> UpdateJobAsync(
        [Description("The job id.")] string jobId,
        [Description("The new due time.")] DateTimeOffset? runAt = null,
        [Description("The new payload, as JSON, checked against the job's payload type.")] JsonElement? payload = null,
        [Description(DryRun)] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.UpdateJobAsync(jobId, runAt, payload, dryRun, cancellationToken);

    [McpServerTool(Name = McpToolNames.TriggerJob, UseStructuredContent = true)]
    [Description("Runs a recurring job now and returns the new execution's id; the next scheduled run does not move. dryRun=true changes nothing.")]
    public Task<TriggerJobResult> TriggerJobAsync(
        [Description("The recurring job's name.")] string name,
        [Description(DryRun)] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.TriggerJobAsync(name, dryRun, cancellationToken);

    [McpServerTool(Name = McpToolNames.RetryJob, Idempotent = true, UseStructuredContent = true)]
    [Description("Runs a dead-lettered, cancelled, expired or skipped job again, with a fresh retry budget. dryRun=true changes nothing and returns the validation result.")]
    public Task<ActionResult> RetryJobAsync(
        [Description("The job id.")] string jobId,
        [Description(DryRun)] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.RetryJobAsync(jobId, dryRun, cancellationToken);

    private const string TagsFilterDescription = "Only jobs that carry every one of these tags, key and value matching exactly, for example {\"order\": \"981\"}.";

    [McpServerTool(Name = McpToolNames.RetryJobs, Idempotent = true, UseStructuredContent = true)]
    [Description("Runs again the jobs that match the filters (dead-lettered when state is left out), oldest first, at most 50 per call with a fresh retry budget each. Call again with cursor set to nextCursor until it is null. dryRun=true changes nothing and lists the jobs that would be replayed.")]
    public Task<BulkResult> RetryJobsAsync(
        [Description("Only jobs of this job name.")] string? jobName = null,
        [Description("Only jobs in this queue.")] string? queue = null,
        [Description("Only jobs run on this node.")] string? nodeId = null,
        [Description("Only the executions of this recurring job.")] string? recurringJobName = null,
        [Description(TagsFilterDescription)] Dictionary<string, string>? tags = null,
        [Description("Only jobs created at or after this instant.")] DateTimeOffset? createdAtOrAfter = null,
        [Description("Only jobs created before this instant.")] DateTimeOffset? createdBefore = null,
        [Description("Only jobs in this state: DeadLettered (the default), Cancelled, Expired or Skipped.")] JobState? state = null,
        [Description("The nextCursor of the previous call, to continue the walk; null for the first call.")] string? cursor = null,
        [Description("Jobs per call, 1 to 50.")] int limit = PageSize,
        [Description("List only; nothing changes.")] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.BulkAsync(McpToolNames.RetryJobs, Filter(jobName, state, queue, nodeId, recurringJobName, tags, createdAtOrAfter, createdBefore), cursor, limit, dryRun, cancellationToken);

    [McpServerTool(Name = McpToolNames.CancelJob, Idempotent = true, UseStructuredContent = true)]
    [Description("Cancels a job. The result is Cancelled (it had not started), Requested (it is running: its token is signalled within a second) or AlreadyFinished. dryRun=true changes nothing and says what would happen.")]
    public Task<CancelJobResult> CancelJobAsync(
        [Description("The job id.")] string jobId,
        [Description(DryRun)] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.CancelJobAsync(jobId, dryRun, cancellationToken);

    [McpServerTool(Name = McpToolNames.CancelJobs, Idempotent = true, UseStructuredContent = true)]
    [Description("Cancels the waiting and running jobs that match the filters, oldest first, at most 50 per call. Call again with cursor set to nextCursor until it is null. dryRun=true changes nothing and lists the jobs that would be cancelled.")]
    public Task<BulkResult> CancelJobsAsync(
        [Description("Only jobs of this job name.")] string? jobName = null,
        [Description("Only jobs in this queue.")] string? queue = null,
        [Description("Only jobs running on this node.")] string? nodeId = null,
        [Description("Only the executions of this recurring job.")] string? recurringJobName = null,
        [Description(TagsFilterDescription)] Dictionary<string, string>? tags = null,
        [Description("Only jobs created at or after this instant.")] DateTimeOffset? createdAtOrAfter = null,
        [Description("Only jobs created before this instant.")] DateTimeOffset? createdBefore = null,
        [Description("Only jobs in this state: Scheduled, Enqueued or Running; all three when left out.")] JobState? state = null,
        [Description("The nextCursor of the previous call, to continue the walk; null for the first call.")] string? cursor = null,
        [Description("Jobs per call, 1 to 50.")] int limit = PageSize,
        [Description("List only; nothing changes.")] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.BulkAsync(McpToolNames.CancelJobs, Filter(jobName, state, queue, nodeId, recurringJobName, tags, createdAtOrAfter, createdBefore), cursor, limit, dryRun, cancellationToken);

    [McpServerTool(Name = McpToolNames.PauseJob, Idempotent = true, UseStructuredContent = true)]
    [Description("Pauses a recurring job, with an optional reason shown to operators, or resumes it with resume=true. dryRun=true changes nothing and returns the validation result.")]
    public Task<ActionResult> PauseJobAsync(
        [Description("The recurring job's name.")] string name,
        [Description("Resume instead of pausing.")] bool resume = false,
        [Description("Why it is paused (at most 500 characters), shown in the dashboard, diagnosis and health.")] string? reason = null,
        [Description(DryRun)] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.PauseJobAsync(name, resume, reason, dryRun, cancellationToken);

    [McpServerTool(Name = McpToolNames.PauseQueue, Idempotent = true, UseStructuredContent = true)]
    [Description("Pauses a queue, with an optional reason shown to operators: none of its jobs starts until it is resumed with resume=true; running jobs finish. dryRun=true changes nothing and returns the validation result.")]
    public Task<ActionResult> PauseQueueAsync(
        [Description("The queue's name.")] string queue,
        [Description("Resume instead of pausing.")] bool resume = false,
        [Description("Why it is paused (at most 500 characters), shown in the dashboard, diagnosis and health.")] string? reason = null,
        [Description(DryRun)] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.PauseQueueAsync(queue, resume, reason, dryRun, cancellationToken);

    [McpServerTool(Name = McpToolNames.BackfillJob, Idempotent = true, UseStructuredContent = true)]
    [Description("Creates one execution per occurrence of a recurring job between from and to (both included, both in the past, at most 1000). An occurrence that already has an execution gets none, so calling it again creates nothing. dryRun=true lists the occurrences and creates nothing.")]
    public Task<BackfillJobResult> BackfillJobAsync(
        [Description("The recurring job's name.")] string name,
        [Description("The start of the range, ISO 8601, included.")] DateTimeOffset from,
        [Description("The end of the range, ISO 8601, included; not in the future.")] DateTimeOffset to,
        [Description("List the occurrences only; nothing is created.")] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.BackfillJobAsync(name, from, to, dryRun, cancellationToken);

    [McpServerTool(Name = McpToolNames.DeleteJob, Destructive = true, UseStructuredContent = true)]
    [Description("Deletes a job with its attempts and logs. dryRun=true changes nothing and returns the validation result.")]
    public Task<ActionResult> DeleteJobAsync(
        [Description("The job id.")] string jobId,
        [Description(DryRun)] bool dryRun = false,
        [Description(ApprovalId)] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
        => operations.DeleteJobAsync(jobId, dryRun, cancellationToken);

    private static JobFilter Filter(
        string? jobName, JobState? state, string? queue, string? nodeId, string? recurringJobName, Dictionary<string, string>? tags,
        DateTimeOffset? createdAtOrAfter, DateTimeOffset? createdBefore) => new()
        {
            JobName = jobName,
            State = state,
            Queue = queue,
            NodeId = nodeId,
            RecurringJobName = recurringJobName,
            Tags = tags is { Count: > 0 } ? tags : null,
            CreatedAtOrAfter = createdAtOrAfter,
            CreatedBefore = createdBefore,
        };
}
