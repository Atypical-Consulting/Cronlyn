using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Cronlyn.Remote;

namespace Cronlyn.Api;

/// <summary>The type of an argument, to read it from a query string and to describe it in the OpenAPI document.</summary>
internal enum ArgumentType
{
    String,
    Integer,
    Boolean,
    DateTime,
    Json,

    /// <summary>Tags, key and value: an object of string pairs in a body, <c>tag=key:value</c> (repeatable) in a query string.</summary>
    Tags,
}

/// <summary>An answer of a route: the value, its source-generated JSON contract and its HTTP status (201 for a recurring job created by PUT).</summary>
internal sealed record ApiResult(object Value, JsonTypeInfo TypeInfo, int Status = 200);

/// <summary>
/// One route of the HTTP API: its method and path under <c>/v1</c>, its operation id (the MCP tool's name where there is one), the argument
/// its <c>{value}</c> becomes (<c>jobId</c>, <c>name</c>, <c>jobName</c>, <c>queue</c> or <c>id</c>), the arguments it accepts (any other is
/// refused), and what it does.
/// </summary>
internal sealed record ApiRoute(
    string Method, string Path, string OperationId, string Summary, string? RouteArgument, IReadOnlyList<(string Name, ArgumentType Type)> Arguments,
    Func<ApiCall, CancellationToken, Task<ApiResult>> RunAsync)
{
    /// <summary>True for a route that takes a JSON body (every change but <c>DELETE</c>, which reads its query, and the preview).</summary>
    public bool HasBody => Method is "POST" or "PATCH" or "PUT";

    /// <summary>Set for a route that streams Server-Sent Events instead of answering once; <see cref="RunAsync"/> is then not called.</summary>
    public Func<Microsoft.AspNetCore.Http.HttpContext, ApiCall, Task>? StreamAsync { get; init; }
}

/// <summary>The arguments of one call, read by name, and the operations to run.</summary>
internal sealed class ApiCall(RemoteOperations operations, IReadOnlyDictionary<string, JsonElement> arguments)
{
    public RemoteOperations Operations => operations;

    public string? String(string name) => Value(name) is { } value
        ? value.ValueKind == JsonValueKind.String ? value.GetString() : throw Wrong(name, "a string")
        : null;

    public string Required(string name) => String(name) ?? throw RemoteOperations.Invalid($"'{name}' is required.");

    public int? Integer(string name) => Value(name) is { } value
        ? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : throw Wrong(name, "an integer")
        : null;

    public long RequiredLong(string name) => Value(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number)
        ? number
        : throw Wrong(name, "an integer");

    public bool Boolean(string name) => Value(name) is { } value
        && (value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Wrong(name, "true or false"));

    public DateTimeOffset? DateTime(string name) => String(name) is { } text
        ? DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : throw Wrong(name, "an ISO 8601 date and time")
        : null;

    public TimeSpan? Duration(string name) => String(name) is { } text
        ? TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) ? span : throw Wrong(name, "a duration such as 00:30:00")
        : null;

    public TEnum? Enum<TEnum>(string name) where TEnum : struct, Enum => String(name) is { } text
        ? System.Enum.TryParse<TEnum>(text, ignoreCase: true, out var value) && System.Enum.IsDefined(value)
            ? value
            : throw RemoteOperations.Invalid($"'{name}' must be one of {string.Join(", ", System.Enum.GetNames<TEnum>())}.")
        : null;

    public JsonElement? Json(string name) => Value(name);

    /// <summary>The <c>tags</c> argument, an object of string pairs; null when absent or empty.</summary>
    public Dictionary<string, string>? Tags()
    {
        if (Value("tags") is not { } value)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.String))
        {
            throw Wrong("tags", "an object of string pairs, for example {\"order\": \"981\"}");
        }

        var tags = value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        return tags.Count > 0 ? tags : null;
    }

    public JobFilter Filter() => new()
    {
        JobName = String("jobName"),
        State = Enum<JobState>("state"),
        Queue = String("queue"),
        NodeId = String("nodeId"),
        RecurringJobName = String("recurringJobName"),
        Tags = Tags(),
        CreatedAtOrAfter = DateTime("createdAtOrAfter"),
        CreatedBefore = DateTime("createdBefore"),
    };

    private JsonElement? Value(string name) => arguments.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static CronlynException Wrong(string name, string what) => RemoteOperations.Invalid($"'{name}' must be {what}.");
}

/// <summary>The routes of the HTTP API, version 1. Each one is a <see cref="RemoteOperations"/> call, which the MCP tools make too.</summary>
internal static class ApiRoutes
{
    /// <summary>The largest page of a list (<c>?limit=</c>); 50 by default.</summary>
    public const int MaxPage = 500;

    private const ArgumentType S = ArgumentType.String;
    private const ArgumentType I = ArgumentType.Integer;
    private const ArgumentType B = ArgumentType.Boolean;
    private const ArgumentType D = ArgumentType.DateTime;
    private const ArgumentType J = ArgumentType.Json;
    private const ArgumentType T = ArgumentType.Tags;

    private static readonly (string, ArgumentType)[] Filter =
        [("jobName", S), ("state", S), ("queue", S), ("nodeId", S), ("recurringJobName", S), ("tags", T), ("createdAtOrAfter", D), ("createdBefore", D)];

    private static readonly (string, ArgumentType)[] Change = [("dryRun", B), ("approvalRequestId", I)];

    private static readonly (string, ArgumentType)[] Bulk = [.. Filter, ("cursor", S), ("limit", I), .. Change];

    /// <summary>The members of one job: the body of <c>POST /v1/jobs</c> without <c>dryRun</c>, and an item of <c>POST /v1/jobs/batch</c>.</summary>
    private static readonly (string Name, ArgumentType Type)[] Job =
        [("jobName", S), ("payload", J), ("runAt", D), ("delaySeconds", I), ("idempotencyKey", S), ("queue", S), ("tenant", S), ("timeToLive", S), ("debounce", B), ("tags", T)];

    private static RemoteJson Json => RemoteJson.Default;

    public static IReadOnlyList<ApiRoute> All { get; } =
    [
        new("GET", "/jobs", OperationIds.ListJobs, "Lists jobs, newest first, a page at a time, with filters.", null,
            [.. Filter, ("cursor", S), ("limit", I)],
            async (c, ct) => new(await c.Operations.ListJobsAsync(c.Filter(), c.String("cursor"), c.Integer("limit") ?? RemoteOperations.PageSize, MaxPage, ct), Json.JobListPage)),
        new("GET", "/events", OperationIds.StreamEvents, "Streams the job changes of the cluster as Server-Sent Events, from now or after Last-Event-ID, with filters.", null,
            [("jobId", S), ("jobName", S), ("queue", S), ("tenant", S), ("tags", T), ("after", S)],
            (_, _) => throw new System.Diagnostics.UnreachableException())
        {
            StreamAsync = EventStream.WriteAsync,
        },
        new("POST", "/jobs", OperationIds.ScheduleJob, "Enqueues an exposed job type now, at runAt or after delaySeconds.", null,
            [.. Job, .. Change],
            async (c, ct) => new(await c.Operations.ScheduleJobAsync(
                c.Required("jobName"), c.Json("payload"), null, null, c.DateTime("runAt"), c.Integer("delaySeconds"), c.Boolean("dryRun"), Options(c), ct),
                Json.ScheduleJobResult)),
        new("POST", "/jobs/batch", OperationIds.ScheduleJobs, "Enqueues 1 to 1000 jobs of exposed job types in one transaction, all or none: 201 with their ids in request order.", null,
            [("jobs", J), .. Change],
            ScheduleJobsAsync),
        new("GET", "/jobs/{id}", OperationIds.GetJob, "One job in full; ?wait= (seconds, at most 60) answers once it is finished or when the wait is over.", "jobId",
            [("wait", I)],
            async (c, ct) => new(await c.Operations.GetJobAsync(c.Required("jobId"), c.Integer("wait") ?? 0, ct), Json.JobDetails)),
        new("PATCH", "/jobs/{id}", OperationIds.UpdateJob, "Moves a job that has not started (runAt) and/or replaces its payload, for an exposed job type only (CRN-JOB-NOT-EXPOSED); runAt alone works for every type.", "jobId",
            [("runAt", D), ("payload", J), .. Change],
            async (c, ct) => new(await c.Operations.UpdateJobAsync(c.Required("jobId"), c.DateTime("runAt"), c.Json("payload"), c.Boolean("dryRun"), ct), Json.UpdateJobResult)),
        new("DELETE", "/jobs/{id}", OperationIds.DeleteJob, "Deletes a job with its attempts and logs.", "jobId",
            Change,
            async (c, ct) => new(await c.Operations.DeleteJobAsync(c.Required("jobId"), c.Boolean("dryRun"), ct), Json.ActionResult)),
        new("POST", "/jobs/{id}/retry", OperationIds.RetryJob, "Runs a dead-lettered, cancelled, expired or skipped job again.", "jobId",
            Change,
            async (c, ct) => new(await c.Operations.RetryJobAsync(c.Required("jobId"), c.Boolean("dryRun"), ct), Json.ActionResult)),
        new("POST", "/jobs/{id}/cancel", OperationIds.CancelJob, "Cancels a job: Cancelled, Requested (running) or AlreadyFinished.", "jobId",
            Change,
            async (c, ct) => new(await c.Operations.CancelJobAsync(c.Required("jobId"), c.Boolean("dryRun"), ct), Json.CancelJobResult)),
        new("GET", "/jobs/{id}/logs", OperationIds.GetExecutionLogs, "The job's log lines, oldest first, secrets redacted.", "jobId",
            [("attempt", I), ("cursor", S), ("limit", I)],
            async (c, ct) => new(await c.Operations.GetExecutionLogsAsync(c.Required("jobId"), c.Integer("attempt"), c.String("cursor"), c.Integer("limit") ?? RemoteOperations.PageSize, ct), Json.ExecutionLogs)),
        new("GET", "/jobs/{id}/explanation", OperationIds.ExplainFailure, "Why the job failed.", "jobId",
            [],
            async (c, ct) => new(await c.Operations.ExplainFailureAsync(c.Required("jobId"), ct), Json.FailureExplanation)),
        new("GET", "/jobs/{id}/diagnosis", OperationIds.DiagnoseJob, "Why the job has not run.", "jobId",
            [],
            async (c, ct) => new(await c.Operations.DiagnoseAsync(null, c.Required("jobId"), ct), Json.DiagnosisResult)),
        new("POST", "/jobs/retry", OperationIds.RetryJobs, "Runs again the finished jobs that match a filter, 50 per call, oldest first.", null,
            Bulk,
            (c, ct) => BulkAsync(c, OperationIds.RetryJobs, ct)),
        new("POST", "/jobs/cancel", OperationIds.CancelJobs, "Cancels the waiting and running jobs that match a filter, 50 per call, oldest first.", null,
            Bulk,
            (c, ct) => BulkAsync(c, OperationIds.CancelJobs, ct)),
        new("POST", "/jobs/delete", OperationIds.DeleteJobs, "Deletes the jobs that match a filter, 50 per call, oldest first.", null,
            Bulk,
            (c, ct) => BulkAsync(c, OperationIds.DeleteJobs, ct)),
        new("GET", "/job-types", OperationIds.ListJobTypes, "The registered job types, whether they are exposed, their payload's JSON schema and schedules.", null,
            [],
            async (c, ct) => new(await c.Operations.ListJobTypesAsync(ct), Json.JobTypeList)),
        new("GET", "/job-types/{name}/diagnosis", OperationIds.DiagnoseJobType, "Why a job name has not run.", "jobName",
            [],
            async (c, ct) => new(await c.Operations.DiagnoseAsync(c.Required("jobName"), null, ct), Json.DiagnosisResult)),
        new("GET", "/recurring-jobs", OperationIds.ListRecurringJobs, "Lists the recurring jobs, of one job type or all, ordered by name, a page at a time.", null,
            [("jobName", S), ("cursor", S), ("limit", I)],
            async (c, ct) => new(await c.Operations.ListRecurringJobsAsync(c.String("jobName"), c.String("cursor"), c.Integer("limit") ?? RemoteOperations.PageSize, MaxPage, ct), Json.RecurringJobList)),
        new("GET", "/recurring-jobs/{name}", OperationIds.GetRecurringJob, "One recurring job: its job type, schedule, payload, source, pause and next due time.", "name",
            [],
            async (c, ct) => new(await c.Operations.GetRecurringJobAsync(c.Required("name"), ct), Json.RecurringJobInfo)),
        new("PUT", "/recurring-jobs/{name}", OperationIds.ScheduleRecurringJob, "Creates or replaces a recurring job of an exposed job type: 201 when created, 200 otherwise.", "name",
            [("jobName", S), ("schedule", J), ("payload", J), .. Change],
            async (c, ct) =>
            {
                var result = await c.Operations.ScheduleJobAsync(
                    c.Required("jobName"), c.Json("payload"), c.Json("schedule") ?? throw RemoteOperations.Invalid("'schedule' is required."), c.Required("name"),
                    null, null, c.Boolean("dryRun"), null, ct);
                return new(result, Json.ScheduleJobResult, result.Change == "created" ? 201 : 200);
            }),
        new("DELETE", "/recurring-jobs/{name}", OperationIds.RemoveRecurringJob, "Removes a recurring job added at runtime; one declared in code or configuration is refused.", "name",
            Change,
            async (c, ct) => new(await c.Operations.RemoveRecurringJobAsync(c.Required("name"), c.Boolean("dryRun"), ct), Json.ActionResult)),
        new("POST", "/recurring-jobs/{name}/preview", OperationIds.PreviewRecurringJob, "The next occurrences, calendars applied: of a schedule for a job type, or of the stored recurring job.", "name",
            [("jobName", S), ("schedule", J), ("count", I)],
            async (c, ct) => new(await c.Operations.PreviewRecurringJobAsync(c.Required("name"), c.String("jobName"), c.Json("schedule"), c.Integer("count") ?? 5, ct), Json.RecurringPreview)),
        new("POST", "/recurring-jobs/{name}/trigger", OperationIds.TriggerJob, "Runs a recurring job now.", "name",
            Change,
            async (c, ct) => new(await c.Operations.TriggerJobAsync(c.Required("name"), c.Boolean("dryRun"), ct), Json.TriggerJobResult)),
        new("POST", "/recurring-jobs/{name}/pause", OperationIds.PauseJob, "Pauses a recurring job, with an optional reason.", "name",
            [("reason", S), .. Change],
            async (c, ct) => new(await c.Operations.PauseJobAsync(c.Required("name"), false, c.String("reason"), c.Boolean("dryRun"), ct), Json.ActionResult)),
        new("POST", "/recurring-jobs/{name}/resume", OperationIds.ResumeJob, "Resumes a recurring job.", "name",
            Change,
            async (c, ct) => new(await c.Operations.PauseJobAsync(c.Required("name"), true, null, c.Boolean("dryRun"), ct), Json.ActionResult)),
        new("POST", "/recurring-jobs/{name}/backfill", OperationIds.BackfillJob, "Creates the missing executions of a past range.", "name",
            [("from", D), ("to", D), .. Change],
            async (c, ct) => new(await c.Operations.BackfillJobAsync(
                c.Required("name"), c.DateTime("from") ?? throw RemoteOperations.Invalid("'from' is required."), c.DateTime("to") ?? throw RemoteOperations.Invalid("'to' is required."),
                c.Boolean("dryRun"), ct), Json.BackfillJobResult)),
        new("GET", "/queues", OperationIds.ListQueues, "The queues, their waiting jobs and pauses.", null,
            [],
            async (c, ct) => new(await c.Operations.ListQueuesAsync(ct), Json.QueueList)),
        new("POST", "/queues/{name}/pause", OperationIds.PauseQueue, "Pauses a queue, with an optional reason.", "queue",
            [("reason", S), .. Change],
            async (c, ct) => new(await c.Operations.PauseQueueAsync(c.Required("queue"), false, c.String("reason"), c.Boolean("dryRun"), ct), Json.ActionResult)),
        new("POST", "/queues/{name}/resume", OperationIds.ResumeQueue, "Resumes a queue.", "queue",
            Change,
            async (c, ct) => new(await c.Operations.PauseQueueAsync(c.Required("queue"), true, null, c.Boolean("dryRun"), ct), Json.ActionResult)),
        new("GET", "/nodes", OperationIds.ListNodes, "The nodes, their roles, queues and running jobs.", null,
            [],
            async (c, ct) => new(await c.Operations.ListNodesAsync(ct), Json.NodeList)),
        new("GET", "/health", OperationIds.GetHealth, "What needs attention, most serious first, and an overall status.", null,
            [],
            async (c, ct) => new(await c.Operations.GetHealthAsync(ct), Json.HealthResult)),
        new("GET", "/approvals", OperationIds.ListApprovals, "Approval requests, pending ones by default.", null,
            [("state", S), ("cursor", S)],
            async (c, ct) => new(await c.Operations.ListApprovalsAsync(c.Enum<ApprovalState>("state") ?? ApprovalState.Pending, c.String("cursor"), ct), Json.ApprovalList)),
        new("POST", "/approvals/{id}/approve", OperationIds.Approve, "Approves a request (four-eyes holds).", "id",
            [("comment", S)],
            async (c, ct) => new(await c.Operations.DecideAsync(c.RequiredLong("id"), true, c.String("comment"), ct), Json.ApprovalSummary)),
        new("POST", "/approvals/{id}/reject", OperationIds.Reject, "Rejects a request.", "id",
            [("comment", S)],
            async (c, ct) => new(await c.Operations.DecideAsync(c.RequiredLong("id"), false, c.String("comment"), ct), Json.ApprovalSummary)),
        new("GET", "/audit", OperationIds.ListAudit, "The audit log, newest first.", null,
            [("actor", S), ("source", S), ("action", S), ("target", S), ("atOrAfter", D), ("before", D), ("cursor", S), ("limit", I)],
            async (c, ct) => new(await c.Operations.ListAuditAsync(new Cronlyn.Storage.AuditQuery
            {
                Actor = c.String("actor"),
                Source = c.String("source"),
                Action = c.String("action"),
                Target = c.String("target"),
                AtOrAfter = c.DateTime("atOrAfter"),
                Before = c.DateTime("before"),
                Cursor = c.String("cursor"),
                Limit = Math.Clamp(c.Integer("limit") ?? RemoteOperations.PageSize, 1, MaxPage),
            }, ct), Json.AuditList)),
    ];

    private static EnqueueOptions Options(ApiCall c) => new()
    {
        IdempotencyKey = c.String("idempotencyKey"), Queue = c.String("queue"), Tenant = c.String("tenant"), TimeToLive = c.Duration("timeToLive"),
        Debounce = c.Boolean("debounce"), Tags = c.Tags(),
    };

    /// <summary><c>POST /v1/jobs/batch</c>: reads each item as the body of <c>POST /v1/jobs</c>; an error names the item's index.</summary>
    private static async Task<ApiResult> ScheduleJobsAsync(ApiCall call, CancellationToken cancellationToken)
    {
        if (call.Json("jobs") is not { ValueKind: JsonValueKind.Array } jobs)
        {
            throw RemoteOperations.Invalid("'jobs' is required: an array of 1 to 1000 jobs, each with the members of POST /v1/jobs.");
        }

        var items = new List<RemoteOperations.BatchItem>(jobs.GetArrayLength());
        foreach (var item in jobs.EnumerateArray())
        {
            try
            {
                items.Add(Item(call.Operations, item));
            }
            catch (CronlynException e)
            {
                throw new CronlynException(e.Code, $"jobs[{items.Count}]: {e.Message}", e.Fix, e);
            }
        }

        var result = await call.Operations.ScheduleJobsAsync(items, call.Boolean("dryRun"), cancellationToken);
        return new(result, Json.ScheduleJobsResult, result.DryRun ? 200 : 201);
    }

    private static RemoteOperations.BatchItem Item(RemoteOperations operations, JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw RemoteOperations.Invalid("A job must be a JSON object with the members of POST /v1/jobs.");
        }

        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var member in item.EnumerateObject())
        {
            arguments[member.Name] = Array.Exists(Job, j => j.Name == member.Name)
                ? member.Value
                : throw RemoteOperations.Invalid($"A job has no member '{member.Name}'; it takes {string.Join(", ", Job.Select(j => j.Name))}.");
        }

        var c = new ApiCall(operations, arguments);
        return new(c.Required("jobName"), c.Json("payload"), c.DateTime("runAt"), c.Integer("delaySeconds"), Options(c));
    }

    private static async Task<ApiResult> BulkAsync(ApiCall call, string operation, CancellationToken cancellationToken)
        => new(await call.Operations.BulkAsync(
            operation, call.Filter(), call.String("cursor"), call.Integer("limit") ?? RemoteOperations.PageSize, call.Boolean("dryRun"), cancellationToken), Json.BulkResult);
}
