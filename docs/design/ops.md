# Design: operations surface (v0.2.0)

Status: revised after review (`review-ops.md`) and the coordinator's decisions (`v020-decisions.md`, which win). Delivered in two pull requests:

- **PR A, the foundation**: the shared shapes every area builds on (storage internal, `JobFilter`, `QueryJobsAsync`, cursor bulk calls, error codes, `IJobScheduler` return values and removals, registration names, policies in `AddSecurity`, approval for every changing MCP tool, strict MCP arguments, startup errors, the shipped-API review items #1, #2, #3, #4, #5, #7 to #15, #18 to #20). No new feature.
- **PR B, the operations features**, on top of PR A and in parallel with SCHEDULING and EVENTS: the HTTP API and remote client, the new MCP tools, `UpdateAsync`, `WaitForCompletionAsync`, health, pause reasons, delegate jobs without a payload, queues per node.

## Principles

1. **One operation, one rule set, every surface.** Code, the dashboard, MCP and the HTTP API reach the same `IJobScheduler` operations. MCP and the HTTP API go through one internal pipeline in core: actor, permission, `Authorize` rules, change cap, approval, audit. A protocol cannot become a way around a policy.
2. **Policy belongs to security, not to a protocol.** Exposed job types, approvals (by `CronlynAction`) and the change cap live in `cronlyn.AddSecurity(...)`.
3. **"Nothing to do" is a return value.** `Task<bool>` or a result enum. Every user or input error is a `CronlynException` with a code in `CronlynErrorCodes`; `ArgumentException` only for null or empty programmer arguments.
4. **One paged query** under every list: `IJobScheduler.QueryJobsAsync(JobFilter, cursor, limit)`.
5. **Fewer, sharper MCP tools.** A filter on an existing tool beats a new tool.

## PR A: foundation

### `JobFilter`, queries and bulk calls

```csharp
public sealed record JobFilter
{
    public string? JobName { get; init; }
    public JobState? State { get; init; }
    public string? Queue { get; init; }
    public string? NodeId { get; init; }
    public string? RecurringJobName { get; init; }
    public DateTimeOffset? CreatedAtOrAfter { get; init; }
    public DateTimeOffset? CreatedBefore { get; init; }
    // Tags (IReadOnlyDictionary<string, string>?) is added by EVENTS with tag storage.
}

Task<Page<JobExecution>> QueryJobsAsync(JobFilter filter, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default);
Task<int> RetryManyAsync(JobFilter filter, CancellationToken cancellationToken = default);   // BREAKING: RetryFilter -> JobFilter
Task<int> CancelManyAsync(JobFilter filter, CancellationToken cancellationToken = default);  // NEW
Task<int> DeleteManyAsync(JobFilter filter, CancellationToken cancellationToken = default);  // NEW
```

- `QueryJobsAsync`: newest first (creation time, then id), `limit` 1 to 500, else `CRN-INVALID-REQUEST`. Replaces `GetExecutionsAsync` (removed).
- Bulk calls walk the matching jobs oldest first with a cursor over (createdAt, id), with `CreatedBefore` pinned to the time of the call, so a job changed once is never changed again by the same call (a replayed job that fails again, a running job asked to cancel, a job a rule refuses). They return how many jobs they changed.
- `RetryManyAsync` without `State` replays dead-lettered jobs; with one, the states `RetryAsync` accepts. `CancelManyAsync` without `State` cancels waiting and running jobs; a finished `State` is `CRN-INVALID-REQUEST`. `DeleteManyAsync` without `State` deletes any state.
- An empty filter is refused with `CRN-INVALID-REQUEST`, for all three (an empty `RetryManyAsync` filter used to mean every dead-lettered job: BREAKING).
- One audit entry per job changed; a job another caller changes meanwhile is skipped and not counted.
- MCP `retry_jobs` becomes cursor based: it answers `nextCursor` (null when done) instead of `remaining`; one change per job counts against the change cap. The dashboard's **Retry all** loops the same way.

### `IJobScheduler` return values and removals

```csharp
Task<CancelResult> CancelAsync(JobId jobId, CancellationToken cancellationToken = default);       // was Task
Task<bool> RetryAsync(JobId jobId, CancellationToken cancellationToken = default);               // was Task + InvalidOperationException
Task<JobDiagnosis?> DiagnoseAsync(JobId jobId, CancellationToken cancellationToken = default);   // null when unknown, was InvalidOperationException
// Removed: GetExecutionsAsync (QueryJobsAsync), Registry (internal plumbing).
// ScheduleRecurringAsync and UpdateRecurringAsync are replaced by SCHEDULING (AddOrUpdateRecurringAsync).
```

- `RetryAsync` accepts `DeadLettered`, `Cancelled`, `Expired` and `Skipped`, with a fresh retry budget and no time-to-live left; false for any other state or an unknown id. A succeeded job is not replayed in place (its result and continuations stay what they were): the dashboard's **Run again** enqueues a copy by name with the stored payload.
- `CancelResult` (`NotFound`, `Cancelled`, `Requested`, `AlreadyFinished`) moves to the `Cronlyn` namespace.
- `EnqueueOptions.Debounce` without `IdempotencyKey` throws `CRN-INVALID-REQUEST` (review #5).

### Errors

Renamed now, constants included, no aliases: `CRN-FORBIDDEN` (`Forbidden`), `CRN-RATE-LIMITED` (`RateLimited`), `CRN-APPROVAL-INVALID` (`ApprovalInvalid`), `CRN-JOB-NOT-EXPOSED` (`JobNotExposed`). New: `CRN-NOT-FOUND`, `CRN-JOB-STATE`, `CRN-INVALID-REQUEST`, `CRN-APPROVAL-REQUIRED` (used by the remote client in PR B). `CronlynAIExtensions.ToolNotAllowed` becomes `CronlynErrorCodes.LlmToolNotAllowed`. `CronlynException` is sealed. SCHEDULING adds `CRN-SCHED-INVALID`, `CRN-RECURRING-CONFLICT`, `CRN-RECURRING-DECLARED`; EVENTS adds `CRN-ALERT-FAILED`.

MCP errors use them: an unknown job id or recurring job is `CRN-NOT-FOUND`, a call the job's state refuses `CRN-JOB-STATE`, invalid arguments `CRN-INVALID-REQUEST`. MCP calls with an argument the tool does not declare are refused with `CRN-INVALID-REQUEST` (a typo must not widen a filter).

### Registration, naming and policies

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddDashboard();     // was builder.Services.AddCronlynDashboard()
    cronlyn.AddMcp();           // CronlynMcpOptions removed: nothing is left in it
    cronlyn.AddSecurity(s =>    // was cronlyn.Security(...)
    {
        s.ExposeJobs("send-reminder");                                // was mcp.ExposeJobs
        s.RequireApproval(CronlynAction.Delete, CronlynAction.Retry); // was mcp.RequireApproval(tool names)
        s.MaxChangesPerMinute = 20;                                   // was mcp.MaxChangesPerMinute
    });
    cronlyn.Retention = TimeSpan.FromDays(30);                        // was cronlyn.Retention.Finished
    cronlyn.NodeTimeout = TimeSpan.FromSeconds(60);                   // was cronlyn.Cluster.NodeTimeout
});

app.MapCronlynDashboard(); // MapCronlynDashboard(string path = "/cronlyn")
app.MapCronlynMcp();       // MapCronlynMcp(string path = "/cronlyn/mcp")
```

- `s.RequireApproval(params CronlynAction[] actions)` accepts every action that changes something and holds every MCP tool that performs it, bulk tools and backfills included. Dashboard users and code are never held.
- `Map*` without its `Add*` (or without `AddCronlyn`) throws at startup naming the missing call:

| Call | Missing | Message |
| --- | --- | --- |
| any `MapCronlyn*` | `AddCronlyn` | `Cronlyn is not registered: call builder.Services.AddCronlyn(...) before app.MapCronlynDashboard().` (the method's name) |
| `MapCronlynDashboard` | `AddDashboard` | `The Cronlyn dashboard is not registered: call cronlyn.AddDashboard() in AddCronlyn.` |
| `MapCronlynMcp` | `AddMcp` | `The Cronlyn MCP server is not registered: call cronlyn.AddMcp() in AddCronlyn.` |

- Fluent `JobBuilder` options become generic extensions, `static T X<T>(this T job, ...) where T : JobBuilder`, so a chain keeps `JobBuilder<TPayload>`: `RateLimit`, `RequireRole`, `RequireSuccessWithin`, `SkipOn` (review #3). `Misfire` becomes a property in SCHEDULING (review #16).

### Approval for every changing MCP tool (security fix, review #2)

Before the move to `AddSecurity`, its own `fix(mcp)` commit: `RequireApproval` accepts every tool that changes something (`schedule_job`, `retry_job`, `retry_jobs`, `pause_job`, `pause_queue`, `backfill_job`, `delete_job`), and each of them takes `approvalRequestId`. Then `RequireApproval` moves to `AddSecurity`, by action.

### Visibility (reviews #1, #4, #9, #10, #11, #12, #18, #19, #20)

- Storage internal: `IJobStorage`, `InMemoryJobStorage` and the storage-only records, with `InternalsVisibleTo` for the providers, Workflows, Dashboard, Mcp, AI and the test projects. Public read models stay: `JobExecution`, `JobAttempt`, `RecurringJob`, `NodeInfo`, `QueueStatus`, `CancelResult`, `Page<T>`, `JobFilter`, `AuditEntry`. `UseInMemory()` stays the public way in.
- Internal: dashboard Razor components; `JobRegistry`, `JobDefinition`, `CronlynBuilder.Jobs`; `CronlynActor` setters, `SecretRedactor`, `RuleBasedScheduleParser`, `WorkflowDefinition`, `CronlynAuthorization.IsConfigured`; the constructors of `ApprovalService`, `FanOutScheduler`, `WorkflowClient`, `LlmModelOptions`; `JobBuilder.Properties`, `CronlynAIExtensions.Keys`.
- `ApprovalService.ListAsync` removed; `QueryAsync(ApprovalState? state = null, string? cursor = null, int limit = 50, ct)`.
- Workflow methods with reflection JSON carry `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`.
- `ApprovalRequest.Link` removed (it put the dashboard path in a core type; the dashboard and `list_approvals` build the link).

## PR B: operations features

### HTTP API (`Cronlyn.Api`)

New package (minimal APIs, NativeAOT compatible, built-in OpenAPI). It owns the API key scheme; `Cronlyn.Mcp` references it. `cronlyn.AddApi()`, `app.MapCronlynApi(string path = "/cronlyn/api")`; `MapCronlynApi` without `AddApi`, or in client mode with `UseApi`, throws at startup.

| Method and route | Operation id | Permission |
| --- | --- | --- |
| `GET /v1/jobs` | `list_jobs` | `jobs:read` |
| `POST /v1/jobs` | `schedule_job` | `jobs:write` |
| `GET /v1/jobs/{id}` (`?wait=` up to 60 s) | `get_job` | `jobs:read` |
| `PATCH /v1/jobs/{id}` | `update_job` | `jobs:write` |
| `DELETE /v1/jobs/{id}` | `delete_job` | `jobs:delete` |
| `POST /v1/jobs/{id}/retry` | `retry_job` | `jobs:write` |
| `POST /v1/jobs/{id}/cancel` | `cancel_job` | `jobs:write` |
| `GET /v1/jobs/{id}/logs` | `get_execution_logs` | `jobs:read` |
| `GET /v1/jobs/{id}/explanation` | `explain_failure` | `jobs:read` |
| `GET /v1/jobs/{id}/diagnosis` | `diagnose_job` | `jobs:read` |
| `POST /v1/jobs/retry` | `retry_jobs` | `jobs:write` |
| `POST /v1/jobs/cancel` | `cancel_jobs` | `jobs:write` |
| `POST /v1/jobs/delete` | `delete_jobs` | `jobs:delete` |
| `GET /v1/job-types` | `list_job_types` | `jobs:read` |
| `GET /v1/job-types/{name}/diagnosis` | `diagnose_job_type` | `jobs:read` |
| `POST /v1/recurring-jobs/{name}/trigger` | `trigger_job` | `jobs:write` |
| `POST /v1/recurring-jobs/{name}/pause` | `pause_job` | `jobs:write` |
| `POST /v1/recurring-jobs/{name}/resume` | `resume_job` | `jobs:write` |
| `POST /v1/recurring-jobs/{name}/backfill` | `backfill_job` | `jobs:write` |
| `GET /v1/queues` | `list_queues` | `jobs:read` |
| `POST /v1/queues/{name}/pause` | `pause_queue` | `jobs:write` |
| `POST /v1/queues/{name}/resume` | `resume_queue` | `jobs:write` |
| `GET /v1/nodes` | `list_nodes` | `jobs:read` |
| `GET /v1/health` | `get_health` | `jobs:read` |
| `GET /v1/approvals` | `list_approvals` | `jobs:read` |
| `POST /v1/approvals/{id}/approve`, `/reject` | `approve`, `reject` | `approvals:decide` |
| `GET /v1/audit` | `list_audit` | `audit:read` |
| `GET /v1/openapi.json` | | authenticated |

The recurring job routes that list and write schedules (`GET /v1/recurring-jobs`, create, change, remove) take SCHEDULING's shapes (`QueryRecurringJobsAsync`, `AddOrUpdateRecurringAsync`) and are added with it; operation ids `list_recurring_jobs`, `schedule_recurring_job`, `remove_recurring_job`.

Conventions:

- Authentication always required: the app's default scheme or a Cronlyn API key. Without `AddSecurity`, `jobs:read` only.
- Version in the path. Until 1.0, v1 may still change with a release note; from 1.0, v1 only grows.
- Filters use `JobFilter`'s names in camelCase everywhere (query string, bodies, MCP): `jobName`, `state`, `queue`, `nodeId`, `recurringJobName`, `createdAtOrAfter`, `createdBefore`, `tag=key:value` (repeatable, from EVENTS).
- Pages: `?cursor=&limit=` (default 50, at most 500), `{ "items": [...], "nextCursor": ... }`.
- Bulk routes: a filter plus `cursor`; each call changes at most 50 jobs, oldest first, and answers the ids changed and `nextCursor` (null when done). `createdBefore` is pinned to the time of the first call inside the cursor. Each job changed counts as one change against `MaxChangesPerMinute`.
- Mutations take a JSON body with the MCP argument names plus `dryRun` and `approvalRequestId`, and require `Content-Type: application/json` (415 otherwise). `DELETE /v1/jobs/{id}` takes them in the query. Request contracts reject unknown members (`JsonUnmappedMemberHandling.Disallow`) with `CRN-INVALID-REQUEST`.
- Dry runs answer 200 with `valid`, `errors` and what the call would do.
- Approval required: 202 with `approvalRequestId`. Redeemed by the same caller, on the same surface, with the same route and arguments, once.
- Errors: RFC 9457 ProblemDetails with `code`, `fix`, `type` = help link. 400 `CRN-INVALID-REQUEST`, `CRN-BACKFILL-RANGE`, `CRN-SCHED-*`; 403 `CRN-FORBIDDEN`, `CRN-JOB-NOT-EXPOSED`, `CRN-APPROVAL-FORBIDDEN`; 404 `CRN-NOT-FOUND`; 409 `CRN-JOB-STATE`, `CRN-APPROVAL-INVALID`, `CRN-RECURRING-*`; 429 `CRN-RATE-LIMITED` with `Retry-After`; 422 any other `CronlynException`; 500 otherwise. On a `false` from `UpdateAsync` or `RetryAsync`, the API reads the job once to answer 404 or 409.
- Audit source `api`, the operation id as action. Redaction and payload visibility as MCP.
- No live event stream in 0.2.0: EVENTS' events are in-process and at most once, so they cannot feed a resumable stream across nodes. Clients poll `QueryJobsAsync`.

### Remote client

```csharp
builder.Services.AddCronlynClient(cronlyn =>
{
    cronlyn.UseApi(new Uri("https://jobs.internal/cronlyn/api"), api => api.ApiKey = builder.Configuration["Cronlyn:ApiKey"]);
    cronlyn.AddGeneratePdfJob();
});

public sealed class CronlynApiClientOptions
{
    public string? ApiKey { get; set; }
    public Func<IServiceProvider, HttpClient>? HttpClient { get; set; }
}
```

- In `Cronlyn` (`HttpClient`, source-generated JSON). Wire contracts internal, `InternalsVisibleTo` for `Cronlyn.Api`.
- Every `IJobScheduler` member maps to a route, except `Chain()`, `WaitUntilIdleAsync` and `GetNextOccurrencesAsync` (until SCHEDULING's recurring routes), which throw `NotSupportedException` naming the alternative.
- Server errors come back as `CronlynException`. A 202 throws `CRN-APPROVAL-REQUIRED` carrying `ApprovalRequestId`; a 429 throws `CRN-RATE-LIMITED` (no automatic retry). Bulk calls loop over `nextCursor`; `WaitForCompletionAsync` repeats `?wait=60` until its timeout.
- The server decides what a client may do: `jobs:write` and `s.ExposeJobs`. To keep a type away from agent keys, add an `Authorize` rule on the caller's name (`api-key:<name>`).
- `UseApi` in `AddCronlyn` throws at startup; a client over HTTP seeds no recurring job.

### MCP tools (21)

| Tool | Permission | Change |
| --- | --- | --- |
| `list_jobs` | `jobs:read` | `JobFilter` filters; items carry the time of their state (next run, or start and node, or finish) |
| `get_job` | `jobs:read` | `waitSeconds` (0 to 60) |
| `get_execution_logs`, `explain_failure`, `diagnose_job` | `jobs:read` | Unchanged |
| `list_job_types` | `jobs:read` | New: name, queue, exposed, payload JSON schema, its recurring schedules with next run and pause (merges the proposed `list_recurring_jobs`) |
| `list_queues`, `list_nodes`, `get_health` | `jobs:read` | New |
| `list_approvals` | `jobs:read` | Unchanged |
| `schedule_job`, `retry_job`, `pause_job`, `pause_queue`, `backfill_job`, `delete_job` | | `pause_*` gain `reason` |
| `retry_jobs` | `jobs:write` | `state`, cursor (PR A) |
| `update_job`, `trigger_job`, `cancel_job`, `cancel_jobs` | `jobs:write` | New |

### `IJobScheduler` additions

```csharp
Task<bool> UpdateAsync(JobId jobId, DateTimeOffset? runAt = null, JsonElement? payload = null, CancellationToken cancellationToken = default);
Task<JobExecution?> WaitForCompletionAsync(JobId jobId, TimeSpan timeout, CancellationToken cancellationToken = default);
Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken = default);
Task<SchedulerHealth> GetHealthAsync(CancellationToken cancellationToken = default);
Task PauseRecurringAsync(string recurringJobName, string? reason = null, CancellationToken cancellationToken = default);
Task PauseQueueAsync(string queue, string? reason = null, CancellationToken cancellationToken = default);
```

- `UpdateAsync`: `Scheduled` or `Enqueued` only, false otherwise; null leaves a field as it is, so a payload cannot be cleared.
- `WaitForCompletionAsync`: returns the job once finished, or as it is when the timeout elapses; null when unknown.
- Health: `SchedulerHealth(HealthStatus Status, IReadOnlyList<HealthItem> Items)`, `HealthItemKind { Failing, Slow, MissedDeadline, NoRecentSuccess, NoLiveNode, DeadLettered, Paused, QueuePaused, NodeDead }`; EVENTS fills the first four, alerts send messages for them.
- Pause reasons: optional, at most 500 characters (`CRN-INVALID-REQUEST` beyond), cleared on resume. `RecurringJob.PauseReason`, `PausedBy`, `PausedAt` (on the row); `QueueStatus` gains the same three.

### Delegate jobs

Only `cronlyn.AddJob(string name, Func<JobContext, CancellationToken, Task> handler, Action<JobBuilder>? configure = null)`. Payload jobs stay `[CronlynJob]` classes. No generator path, no analyzer.

### Queues per node

`NodeOptions.Queues` (`IReadOnlyList<string>?`, null = every queue): a filter, priority stays `cronlyn.Queues`. An empty list stops the app at startup. `NodeInfo.Queues` stored for `list_nodes` and the `NoLiveNode` diagnosis.

## Rejected

`IJobStorage` over HTTP; a `Cronlyn.Client` package; `RescheduleAsync` plus `UpdatePayloadAsync`; `TriggerJobAndWaitAsync`; `TimeoutException` on a wait; `RequeueAsync`; retrying a succeeded job in place; payload delegate jobs and their generator path; `object?` by-name payloads; `remaining` in bulk answers; SSE in 0.2.0; `list_running`, `query_history`, `list_recurring_jobs` as separate MCP tools; `delete_jobs` and `list_audit` on MCP; per-node queue order.

## Overlaps

- **SCHEDULING**: owns recurring jobs (`RecurringJob` shape, `AddOrUpdateRecurringAsync`, `QueryRecurringJobsAsync`, removal of `ScheduleRecurringAsync`/`UpdateRecurringAsync`, `Misfire` property, review #6/#16/#17, recurring parameter renames). PR B adds the pause reason fields on its row.
- **EVENTS**: adds `JobFilter.Tags`, health item kinds from monitors, alerts.
