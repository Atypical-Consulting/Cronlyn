using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cronlyn.Remote;

// The answers of the remote operations, shared by the MCP tools, the HTTP API and the remote client (UseApi). Names are the wire names
// in camelCase.

/// <summary>A page of <c>list_jobs</c>: only what a caller needs to pick a job; pass <see cref="NextCursor"/> back for the next page.</summary>
internal sealed record JobListPage(IReadOnlyList<JobSummary> Items, string? NextCursor);

/// <summary>A job in a list, with the time of its state: the next run when waiting, the start and node when running, the finish when finished.</summary>
internal sealed record JobSummary(
    string Id,
    string Name,
    JobState State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? NextRunAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? StartedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NodeId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? FinishedAt = null);

/// <summary>The result of <c>diagnose_job</c>: the execution the findings are about, if any, and each reason found, the most blocking first.</summary>
internal sealed record DiagnosisResult(string JobName, string? JobId, IReadOnlyList<DiagnosisItem> Findings);

/// <summary>One reason of <c>diagnose_job</c>: the check (<c>Paused</c>, <c>RateLimit</c>...) and a sentence.</summary>
internal sealed record DiagnosisItem(string Check, string Message);

/// <summary>The result of <c>backfill_job</c>: the range's occurrences and how many executions were created (0 for a dry run).</summary>
/// <remarks>With <see cref="ApprovalRequestId"/>, the call needs a human approval first and nothing was created.</remarks>
internal sealed record BackfillJobResult(string Name, bool DryRun, IReadOnlyList<DateTimeOffset> Occurrences, int Created, long? ApprovalRequestId = null);

/// <summary>One job in full (<c>get_job</c>).</summary>
internal sealed record JobDetails(
    string Id, string Name, JobState State, string Queue, string? Payload, DateTimeOffset CreatedAt, DateTimeOffset DueAt,
    DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, int Attempt, string? ErrorCode, string? Result,
    string? RecurringJobName, RecurringSchedule? Schedule, bool? IsPaused, IReadOnlyDictionary<string, string> Tags, IReadOnlyList<AttemptSummary> Attempts,
    string? NodeId = null);

/// <summary>One attempt of a job in full, with its run report: the summary (redacted when saved) and the named metrics the job recorded.</summary>
internal sealed record AttemptSummary(
    int Number, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, AttemptOutcome? Outcome, string? ExceptionType, string? ExceptionMessage, string? ErrorCode,
    string? Summary, IReadOnlyDictionary<string, double> Metrics);

/// <summary>A page of <c>get_execution_logs</c>: pass <see cref="NextCursor"/> back for the next lines; null on the last page.</summary>
internal sealed record ExecutionLogs(string JobId, IReadOnlyList<ExecutionLogLine> Lines, string? NextCursor);

/// <summary>One log line of a job.</summary>
internal sealed record ExecutionLogLine(int Attempt, DateTimeOffset Timestamp, string Level, string? Category, string Message, string? Exception);

/// <summary>The result of <c>schedule_job</c>. With <see cref="DryRun"/>, nothing was scheduled.</summary>
/// <remarks>With <see cref="ApprovalRequestId"/>, the call needs a human approval first and nothing was scheduled.</remarks>
/// <remarks>With a schedule, <see cref="Change"/> says what the call did to the recurring job: <c>created</c>, <c>updated</c> or <c>unchanged</c>.</remarks>
internal sealed record ScheduleJobResult(
    bool DryRun, bool Valid, IReadOnlyList<string> Errors, string? JobId, IReadOnlyList<DateTimeOffset> NextOccurrences, long? ApprovalRequestId = null, string? Change = null);

/// <summary>The result of <c>schedule_jobs</c>: one job per request, in request order. With <see cref="DryRun"/>, nothing was stored.</summary>
internal sealed record ScheduleJobsResult(bool DryRun, IReadOnlyList<ScheduledJob> Jobs);

/// <summary>One job of <c>schedule_jobs</c>: its id (null for a dry run), and false for <see cref="Created"/> when its idempotency key was already stored.</summary>
internal sealed record ScheduledJob(string? Id, bool Created);

/// <summary>The result of <c>retry_job</c>, <c>pause_job</c>, <c>pause_queue</c> and <c>delete_job</c>. With <see cref="DryRun"/>, nothing changed.</summary>
/// <remarks>With <see cref="ApprovalRequestId"/>, the call needs a human approval first and nothing changed.</remarks>
internal sealed record ActionResult(string Target, bool DryRun, bool Valid, IReadOnlyList<string> Errors, long? ApprovalRequestId = null);

/// <summary>The result of <c>update_job</c>: the due time the job has (or would have, for a dry run).</summary>
internal sealed record UpdateJobResult(string JobId, bool DryRun, bool Valid, IReadOnlyList<string> Errors, DateTimeOffset? DueAt, long? ApprovalRequestId = null);

/// <summary>The result of <c>trigger_job</c>: the id of the execution it created; null for a dry run.</summary>
internal sealed record TriggerJobResult(string Name, bool DryRun, bool Valid, IReadOnlyList<string> Errors, string? JobId, long? ApprovalRequestId = null);

/// <summary>The result of <c>cancel_job</c>: <c>Cancelled</c>, <c>Requested</c>, <c>AlreadyFinished</c>, or <c>NotFound</c> (what a dry run would do).</summary>
internal sealed record CancelJobResult(string JobId, bool DryRun, bool Valid, IReadOnlyList<string> Errors, CancelResult? Result, long? ApprovalRequestId = null);

/// <summary>
/// A page of <c>retry_jobs</c>, <c>cancel_jobs</c> or <c>delete_jobs</c>: the jobs changed by this call (with <see cref="DryRun"/>, the jobs
/// that would be); pass <see cref="NextCursor"/> back as <c>cursor</c> for the next page, null once every job was walked.
/// </summary>
/// <remarks>With <see cref="ApprovalRequestId"/>, the call needs a human approval first and nothing changed.</remarks>
internal sealed record BulkResult(bool DryRun, IReadOnlyList<string> JobIds, string? NextCursor, long? ApprovalRequestId = null);

/// <summary>A page of <c>list_approvals</c>: pass <see cref="NextCursor"/> back for the next page; null on the last page.</summary>
internal sealed record ApprovalList(IReadOnlyList<ApprovalSummary> Items, string? NextCursor);

/// <summary>One approval request, with the link to its dashboard page (relative to the dashboard's path).</summary>
internal sealed record ApprovalSummary(
    long Id, string Source, string RequestedBy, string Action, string? Target, ApprovalState State, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, string Link);

/// <summary>The answer of <c>list_job_types</c>.</summary>
internal sealed record JobTypeList(IReadOnlyList<JobTypeInfo> Items);

/// <summary>A registered job type: its queue, whether remote callers may schedule it, its payload's JSON schema, its recurring jobs and its own retention (null: the global one).</summary>
internal sealed record JobTypeInfo(string Name, string Queue, bool Exposed, JsonElement? PayloadSchema, IReadOnlyList<ScheduleInfo> Schedules, TimeSpan? Retention = null);

/// <summary>A recurring schedule of a job type, with its next run and its pause.</summary>
internal sealed record ScheduleInfo(
    string Name, RecurringSchedule Schedule, DateTimeOffset? NextRunAt, DateTimeOffset? LastOccurrence, bool IsPaused, string? PausedBy, DateTimeOffset? PausedAt, string? PauseReason);

/// <summary>A page of <c>list_recurring_jobs</c>, ordered by name: pass <see cref="NextCursor"/> back for the next page; null on the last page.</summary>
internal sealed record RecurringJobList(IReadOnlyList<RecurringJobInfo> Items, string? NextCursor);

/// <summary>
/// A recurring job (<c>list_recurring_jobs</c>, <c>get_recurring_job</c>): its job type, schedule, payload (shown to callers with
/// <c>jobs:write</c>), who declared it, its pause and its next due time (null once it has ended).
/// </summary>
internal sealed record RecurringJobInfo(
    string Name, string JobName, RecurringSchedule Schedule, string? Payload, RecurringJobSource Source, bool IsPaused, string? PauseReason,
    string? PausedBy, DateTimeOffset? PausedAt, DateTimeOffset CreatedAt, DateTimeOffset? LastOccurrence, DateTimeOffset? NextDueAt, int OccurrenceCount,
    DateTimeOffset UpdatedAt, string? UpdatedBy);

/// <summary>The answer of <c>preview_recurring_job</c>: the next occurrences, the calendars applied.</summary>
internal sealed record RecurringPreview(string Name, IReadOnlyList<DateTimeOffset> NextOccurrences);

/// <summary>The answer of <c>list_queues</c>, highest priority first.</summary>
internal sealed record QueueList(IReadOnlyList<QueueInfo> Items);

/// <summary>A queue: how many jobs wait in it, and its pause.</summary>
internal sealed record QueueInfo(string Name, long Waiting, bool IsPaused, string? PausedBy, DateTimeOffset? PausedAt, string? PauseReason);

/// <summary>The answer of <c>list_nodes</c>.</summary>
internal sealed record NodeList(IReadOnlyList<NodeSummary> Items);

/// <summary>A node: status, roles, the queues it claims (null: every queue), start, last heartbeat and how many jobs it runs.</summary>
internal sealed record NodeSummary(
    string NodeId, NodeStatus Status, IReadOnlyList<string> Roles, IReadOnlyList<string>? Queues, DateTimeOffset StartedAt, DateTimeOffset LastHeartbeatAt, long Running);

/// <summary>The answer of <c>get_health</c>: the overall status and what needs attention, most serious first.</summary>
internal sealed record HealthResult(string Status, IReadOnlyList<HealthItemInfo> Items);

/// <summary>One item of <c>get_health</c>.</summary>
internal sealed record HealthItemInfo(HealthItemKind Kind, string Target, string Message, int Count, DateTimeOffset? At);

/// <summary>A page of <c>list_audit</c>, newest first.</summary>
internal sealed record AuditList(IReadOnlyList<AuditEntry> Items, string? NextCursor);

/// <summary>The answer of a call held for approval (HTTP 202): nothing changed until a person approves the request.</summary>
internal sealed record ApprovalRequired(long ApprovalRequestId, string Message);

/// <summary>An RFC 9457 problem with the Cronlyn error code and fix.</summary>
internal sealed record CronlynProblem(string Type, string Title, int Status, string Detail, string Code, string Fix, string? Instance);

/// <summary>Source-generated JSON for the remote answers and requests (NativeAOT): camelCase names, enums as strings.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(JobListPage))]
[JsonSerializable(typeof(JobDetails))]
[JsonSerializable(typeof(ExecutionLogs))]
[JsonSerializable(typeof(FailureExplanation))]
[JsonSerializable(typeof(DiagnosisResult))]
[JsonSerializable(typeof(BackfillJobResult))]
[JsonSerializable(typeof(ScheduleJobResult))]
[JsonSerializable(typeof(ScheduleJobsResult))]
[JsonSerializable(typeof(ActionResult))]
[JsonSerializable(typeof(UpdateJobResult))]
[JsonSerializable(typeof(TriggerJobResult))]
[JsonSerializable(typeof(CancelJobResult))]
[JsonSerializable(typeof(BulkResult))]
[JsonSerializable(typeof(ApprovalList))]
[JsonSerializable(typeof(ApprovalSummary))]
[JsonSerializable(typeof(JobTypeList))]
[JsonSerializable(typeof(RecurringJobList))]
[JsonSerializable(typeof(RecurringJobInfo))]
[JsonSerializable(typeof(RecurringPreview))]
[JsonSerializable(typeof(QueueList))]
[JsonSerializable(typeof(NodeList))]
[JsonSerializable(typeof(HealthResult))]
[JsonSerializable(typeof(AuditList))]
[JsonSerializable(typeof(ApprovalRequired))]
[JsonSerializable(typeof(CronlynProblem))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(SortedDictionary<string, JsonElement>))]
[JsonSerializable(typeof(SortedDictionary<string, string>), TypeInfoPropertyName = "SortedDictionaryStringString")]
internal sealed partial class RemoteJson : JsonSerializerContext;
