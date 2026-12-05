# Design: operations surface (v0.2.0)

Status: proposal for review. Nothing here is implemented yet. Scenarios and docs pages already describe this design; they stay red until it is built.

Scope: the HTTP API and its remote client, the MCP tools, `IJobScheduler` additions, pauses with a reason, delegate jobs, queues per node, and startup errors of the `Map*` entry points. It also folds in the review of the shipped 0.1.0 API (items #2, #7, #8, #12, #13, #14, and the constraints of #1, #9, #10).

## Principles

1. **One operation, one rule set, every surface.** Code, the dashboard, MCP and the HTTP API reach the same `IJobScheduler` operations. MCP and the HTTP API go through one internal pipeline in core (`RemoteCall`): actor, permission, `Authorize` rules, change cap, approval, audit. MCP stops owning its copy of it. A protocol cannot become a way around a policy: an agent refused or held for approval on MCP is refused or held the same way on HTTP with the same key.
2. **Policy belongs to security, not to a protocol.** Exposed job types, approvals and the change cap move from `AddMcp(...)` to `cronlyn.AddSecurity(...)`.
3. **"Nothing to do" is a return value, not an exception** (review #7). `Task<bool>` or a result enum; `CronlynException` for refused or invalid operations; BCL exceptions only for programmer errors (null, empty name).
4. **One paged query** (review #8) under every list: `IJobScheduler.QueryJobsAsync`, the MCP `list_jobs` tool, `GET /v1/jobs` and the dashboard.
5. **Fewer, sharper MCP tools.** An agent picks tools from their descriptions; two tools that overlap cost it accuracy. A filter on an existing tool beats a new tool.

## 1. HTTP API

New package **`Cronlyn.Api`** (ASP.NET Core minimal APIs, NativeAOT compatible through the request delegate generator, `Microsoft.AspNetCore.OpenApi` for the document). It also takes over the API key scheme from `Cronlyn.Mcp`, which now references `Cronlyn.Api`: both endpoints accept the same keys.

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddApi();
    cronlyn.AddSecurity(s =>
    {
        s.AddApiKeys(builder.Configuration.GetSection("Cronlyn:ApiKeys"));
        s.MapRole("ops-admin", CronlynPermissions.All);
        s.ExposeJobs("generate-pdf");
    });
});

var app = builder.Build();
app.MapCronlynApi(); // /cronlyn/api/v1/...
```

```csharp
public static CronlynBuilder AddApi(this CronlynBuilder cronlyn);
public static IEndpointConventionBuilder MapCronlynApi(this IEndpointRouteBuilder endpoints, string path = "/cronlyn/api");
```

`AddApi` takes no options: everything that decides who may do what is in `AddSecurity`.

### Routes (v1)

The operation id of each route is the name of the MCP tool doing the same thing, where there is one; it is also the audit log's `Action`.

| Method and route | Operation id | Permission | `IJobScheduler` |
| --- | --- | --- | --- |
| `GET /v1/jobs` | `list_jobs` | `jobs:read` | `QueryJobsAsync` |
| `POST /v1/jobs` | `schedule_job` | `jobs:write` | `EnqueueAsync`, `ScheduleAsync` (exposed job types only) |
| `GET /v1/jobs/{id}` (`?wait=` up to 60 s) | `get_job` | `jobs:read` | `GetJobAsync`, `WaitForCompletionAsync` |
| `PATCH /v1/jobs/{id}` | `update_job` | `jobs:write` | `UpdateAsync` |
| `DELETE /v1/jobs/{id}` | `delete_job` | `jobs:delete` | `DeleteAsync` |
| `POST /v1/jobs/{id}/retry` | `retry_job` | `jobs:write` | `RetryAsync` |
| `POST /v1/jobs/{id}/cancel` | `cancel_job` | `jobs:write` | `CancelAsync` |
| `GET /v1/jobs/{id}/logs` | `get_execution_logs` | `jobs:read` | |
| `GET /v1/jobs/{id}/explanation` | `explain_failure` | `jobs:read` | `IFailureExplainer` |
| `GET /v1/jobs/{id}/diagnosis` | `diagnose_job` | `jobs:read` | `DiagnoseAsync(JobId)` |
| `POST /v1/jobs/retry` | `retry_jobs` | `jobs:write` | `RetryManyAsync` (one page per call) |
| `POST /v1/jobs/cancel` | `cancel_jobs` | `jobs:write` | `CancelManyAsync` (one page per call) |
| `POST /v1/jobs/delete` | `delete_jobs` | `jobs:delete` | `DeleteManyAsync` (one page per call) |
| `GET /v1/job-types` | `list_job_types` | `jobs:read` | |
| `GET /v1/job-types/{name}/diagnosis` | `diagnose_job` | `jobs:read` | `DiagnoseAsync(string)` |
| `GET /v1/recurring-jobs` | `list_recurring_jobs` | `jobs:read` | `GetRecurringJobsAsync` |
| `PUT /v1/recurring-jobs/{name}` | `schedule_job` | `jobs:write` | `ScheduleRecurringAsync` |
| `POST /v1/recurring-jobs/{name}/trigger` | `trigger_job` | `jobs:write` | `TriggerRecurringAsync` |
| `POST /v1/recurring-jobs/{name}/pause`, `/resume` | `pause_job` | `jobs:write` | `PauseRecurringAsync`, `ResumeRecurringAsync` |
| `POST /v1/recurring-jobs/{name}/backfill` | `backfill_job` | `jobs:write` | `BackfillAsync` |
| `GET /v1/queues` | `list_queues` | `jobs:read` | `GetQueuesAsync` |
| `POST /v1/queues/{name}/pause`, `/resume` | `pause_queue` | `jobs:write` | `PauseQueueAsync`, `ResumeQueueAsync` |
| `GET /v1/nodes` | `list_nodes` | `jobs:read` | `GetNodesAsync` |
| `GET /v1/health` | `get_health` | `jobs:read` | `GetHealthAsync` |
| `GET /v1/approvals` | `list_approvals` | `jobs:read` | `ApprovalService.QueryAsync` |
| `POST /v1/approvals/{id}/approve`, `/reject` | `approve`, `reject` | `approvals:decide` | `ApprovalService` (four-eyes holds) |
| `GET /v1/audit` | `list_audit` | `audit:read` | |
| `GET /v1/events` | `events` | `jobs:read` | Server-sent events, see below |
| `GET /v1/openapi.json` | | authenticated | The OpenAPI document |

### Conventions

- **Authentication**: always required, like MCP: the app's default scheme or a Cronlyn API key (`Authorization: Bearer crn_...` or `X-Api-Key`). Without `AddSecurity`, any authenticated caller has `jobs:read` only.
- **Versioning**: the version is a path segment. Within v1, changes are additive only (new routes, new optional fields). A breaking change maps `/v2` next to `/v1`.
- **Pagination**: `?cursor=&limit=`, at most 50 per page (the MCP and dashboard size). Every list answers `{ "items": [...], "nextCursor": "..." }`; `nextCursor` is null on the last page. Cursors are opaque, the same as MCP's.
- **Bulk routes** change one page per call (at most 50, oldest first) and answer the ids changed and `remaining`, like `retry_jobs`. A request takes bounded time whatever the backlog.
- **Mutations** take a JSON body carrying the operation's arguments plus `dryRun` and `approvalRequestId`, with the MCP argument names. They require `Content-Type: application/json` (415 otherwise), so a cross-site form cannot call them even when the app's default scheme is a cookie. `DELETE /v1/jobs/{id}` takes `?dryRun=&approvalRequestId=` instead (a cross-site `DELETE` is always preflighted, and Cronlyn adds no CORS policy).
- **Dry runs** answer 200 with `{ "dryRun": true, "valid": ..., "errors": [...] }` plus what the operation would do (occurrences, the new due time, the jobs a bulk call would change). A dry run never fails validation with an error status, as on MCP.
- **Approval required**: 202 Accepted with `{ "approvalRequestId": 7 }`; nothing changed. The caller sends the same request again with `approvalRequestId`. An approval is redeemed on the surface that created it (an MCP approval is not good for the API), by the same caller, for the same operation and arguments, once.
- **Redaction**: the same `SecretRedactor` as MCP on logs, attempt errors, results, explanations, audit arguments and pause reasons. Payloads follow `PayloadPermission` (`jobs:write` by default), as in `get_job`.
- **Audit**: every mutation and every refusal, with source `api`, the operation id as action, the caller's identity (`api-key:<name>` for a key). The `IJobScheduler` operation underneath writes its own entry (`retry`, `pause`...), as it does for MCP today.
- **Errors**: RFC 9457 ProblemDetails (`application/problem+json`), built-in `IProblemDetailsService`:

```json
{
  "type": "https://cronlyn.dev/errors/CRN-FORBIDDEN",
  "title": "Forbidden",
  "status": 403,
  "detail": "retry_job needs the permission jobs:write.",
  "code": "CRN-FORBIDDEN",
  "fix": "Map the caller's role, scope, claim or API key to jobs:write in cronlyn.AddSecurity(...).",
  "instance": "/cronlyn/api/v1/jobs/0193.../retry"
}
```

| Code | Status |
| --- | --- |
| `CRN-INVALID-REQUEST` (new) | 400, with `errors` per field |
| `CRN-BACKFILL-RANGE`, `CRN-SCHED-*` | 400 |
| `CRN-FORBIDDEN`, `CRN-JOB-NOT-EXPOSED`, `CRN-APPROVAL-FORBIDDEN` | 403 |
| `CRN-NOT-FOUND` (new) | 404 |
| `CRN-JOB-STATE` (new), `CRN-APPROVAL-INVALID` | 409 |
| `CRN-RATE-LIMITED` | 429 with `Retry-After` |
| Any other `CronlynException` | 422 |
| Anything else | 500, no detail |

### Live event stream: yes, as server-sent events

`GET /v1/events` streams `text/event-stream` through the built-in `TypedResults.ServerSentEvents`. Filters: `?job=&queue=&type=`. Each event is `{ type, jobId, jobName, queue, state, at }` (no payload, no logs). The `Read` rules filter it per caller. A comment line every 15 seconds keeps proxies from closing the connection. `Last-Event-ID` resumes where the stream stopped, within the retention of the event source.

The event types and their source belong to the EVENTS area (job lifecycle events across nodes). This route only exposes them; until EVENTS lands, it is not implemented. MCP gets no stream: its transport is stateless, and agents poll with `get_job(wait)` and `get_health`.

### Remote client: yes, `IJobScheduler` over HTTP in client mode

```csharp
builder.Services.AddCronlynClient(cronlyn =>
{
    cronlyn.UseApi(new Uri("https://jobs.internal/cronlyn/api"), api => api.ApiKey = builder.Configuration["Cronlyn:ApiKey"]);
    cronlyn.AddGeneratePdfJob();
});
```

```csharp
public CronlynBuilder UseApi(Uri baseAddress, Action<CronlynApiClientOptions>? configure = null); // client mode only

public sealed class CronlynApiClientOptions
{
    public string? ApiKey { get; set; }
    public Func<IServiceProvider, HttpClient>? HttpClient { get; set; } // IHttpClientFactory, bearer tokens, service discovery
}
```

- It lives in `Cronlyn` (`HttpClient` and source-generated JSON only, NativeAOT-safe), so a client app needs no ASP.NET Core and no storage credentials. The wire contracts are internal to core, with `InternalsVisibleTo` for `Cronlyn.Api`; neither side exposes `IJobStorage` (review #1).
- Every `IJobScheduler` member maps to a route in the table above, except `WaitUntilIdleAsync` (a test helper) and `Chain()`, which throw `NotSupportedException` with a message naming the alternative. Typed payloads are serialized in the client with its registered `JsonTypeInfo`, then validated again by the server.
- Errors come back as the same `CronlynException` (code, message, fix, help link). Bulk calls loop over pages until `remaining` is 0. `WaitForCompletionAsync` repeats `?wait=60` until its timeout.
- The server decides what the client may do: its key needs `jobs:write`, and the job types it enqueues must be exposed (`s.ExposeJobs`). The audit log shows `api-key:<name>`, source `api`.
- `UseApi` in `AddCronlyn` (a node) throws at startup: a node needs storage.
- Over HTTP, a client seeds no recurring job: schedules belong to the nodes.

**Rejected:** exposing `IJobStorage` over HTTP (it bypasses permissions, rules and audit, and leases cannot cross HTTP); a separate `Cronlyn.Client` package (one more package for a few hundred lines with no dependency).

## 2. MCP tools

From 13 to 22 tools. New ones in bold; changed ones in italics.

| Tool | Permission | Change |
| --- | --- | --- |
| *`list_jobs`* | `jobs:read` | Filters `jobName`, `state`, `queue`, `node`, `from`, `to` (creation time), so it is also the history query. Each item: id, name, state and the time that matters for its state: the next run when waiting, the start and the node when running, the finish when finished. `list_jobs(state: Running)` is the running list |
| *`get_job`* | `jobs:read` | `waitSeconds` (0 to 60): returns once the job finishes, or when the wait is over, whatever its state. Agents trigger then wait without polling |
| `get_execution_logs`, `explain_failure`, `diagnose_job` | `jobs:read` | Unchanged (diagnosis messages carry the pause reason) |
| **`list_job_types`** | `jobs:read` | The registered job types: name, queue, schedule, whether exposed, and the payload's JSON schema (`JsonSchemaExporter` over the registered `JsonTypeInfo`, NativeAOT-safe). Agents stop guessing payloads for `schedule_job` |
| **`list_recurring_jobs`** | `jobs:read` | Name, cron, time zone, next run, last occurrence, paused with its reason |
| **`list_queues`** | `jobs:read` | Name, paused with its reason, waiting jobs |
| **`list_nodes`** | `jobs:read` | Id, status, roles, queues, started at, last heartbeat, running jobs |
| **`get_health`** | `jobs:read` | What needs attention, most serious first; see below |
| `list_approvals` | `jobs:read` | Unchanged |
| *`schedule_job`* | `jobs:write` | Accepts `approvalRequestId` |
| **`update_job`** | `jobs:write` | New due time and/or payload of a job that has not started; dry run shows the result |
| **`trigger_job`** | `jobs:write` | Runs a recurring job now |
| *`retry_job`* | `jobs:write` | Any finished job, not only dead-lettered |
| *`retry_jobs`* | `jobs:write` | `state` filter (default `DeadLettered`); accepts `approvalRequestId` |
| **`cancel_job`** | `jobs:write` | Cancels one job; the result says `Cancelled`, `Requested` (running), `AlreadyFinished` |
| **`cancel_jobs`** | `jobs:write` | Cancels the waiting or running jobs that match a filter, 50 per call, like `retry_jobs` |
| *`pause_job`*, *`pause_queue`* | `jobs:write` | `reason` |
| *`backfill_job`* | `jobs:write` | Accepts `approvalRequestId` |
| `delete_job` | `jobs:delete` | Unchanged |

Every tool that changes something accepts `dryRun` and `approvalRequestId` (review #2), and goes through the change cap and the audit. Bulk tools apply the `Authorize` rules to each job.

**Health**: `IJobScheduler.GetHealthAsync()` returns `SchedulerHealth(HealthStatus Status, IReadOnlyList<HealthItem> Items)`; `get_health`, `GET /v1/health` and the dashboard home page show it.

| `HealthItemKind` | Found when | Status |
| --- | --- | --- |
| `Overdue` | A job with `RequireSuccessWithin` has no success within its window (the `cronlyn-job:<name>` health check) | Unhealthy |
| `NoLiveNode` | No live node, or none with the roles or the queue a waiting job needs | Unhealthy |
| `DeadLettered` | Dead-lettered jobs, one item per job name, with the count and the latest | Degraded |
| `Paused` | A recurring job is paused, with its reason, who and since when | Degraded |
| `QueuePaused` | A queue is paused, with its reason, who and since when | Degraded |
| `NodeDead` | A node was marked dead in the last 24 hours | Degraded |

Alert incidents from the EVENTS area (monitors) would be one more kind.

**Rejected:** `list_running` (it is `list_jobs(state: Running)`); `query_history` (it is `list_jobs` with a time range); `delete_jobs` on MCP (deleting many jobs is a human decision; the dashboard and API have it); `list_audit` on MCP (agents do not need to read who did what; `audit:read` stays a human permission); a separate "trigger and wait" tool (`trigger_job` then `get_job(waitSeconds)`).

## 3. `IJobScheduler`

```csharp
public interface IJobScheduler
{
    // Enqueue and schedule: unchanged, except the by-name overloads take object? (BREAKING, binary)
    Task<JobId> EnqueueAsync(string jobName, object? payload = null, EnqueueOptions? options = null, CancellationToken cancellationToken = default);
    Task<JobId> ScheduleAsync(string jobName, object? payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default);

    // One pending job
    Task<bool> UpdateAsync(JobId jobId, DateTimeOffset? runAt = null, object? payload = null, CancellationToken cancellationToken = default); // NEW
    Task<JobExecution?> WaitForCompletionAsync(JobId jobId, TimeSpan timeout, CancellationToken cancellationToken = default);             // NEW

    // One job, "nothing to do" as a result (review #7)
    Task<CancelResult> CancelAsync(JobId jobId, CancellationToken cancellationToken = default);   // BREAKING: was Task
    Task<bool> RetryAsync(JobId jobId, CancellationToken cancellationToken = default);           // BREAKING: was Task + InvalidOperationException; any finished job
    Task<bool> DeleteAsync(JobId jobId, CancellationToken cancellationToken = default);          // unchanged

    // Many jobs, by filter
    Task<int> RetryManyAsync(JobFilter filter, CancellationToken cancellationToken = default);   // BREAKING: RetryFilter -> JobFilter
    Task<int> CancelManyAsync(JobFilter filter, CancellationToken cancellationToken = default);  // NEW
    Task<int> DeleteManyAsync(JobFilter filter, CancellationToken cancellationToken = default);  // NEW

    // Reads
    Task<Page<JobExecution>> QueryJobsAsync(JobFilter filter, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default); // NEW, replaces GetExecutionsAsync (review #8)
    Task<IReadOnlyList<RecurringJob>> GetRecurringJobsAsync(CancellationToken cancellationToken = default); // NEW
    Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken = default);            // NEW
    Task<SchedulerHealth> GetHealthAsync(CancellationToken cancellationToken = default);                   // NEW

    // Pauses carry a reason (BREAKING: positional CancellationToken)
    Task PauseRecurringAsync(string name, string? reason = null, CancellationToken cancellationToken = default);
    Task PauseQueueAsync(string queue, string? reason = null, CancellationToken cancellationToken = default);

    // Removed: GetExecutionsAsync (QueryJobsAsync), Registry (review #9)
}

public sealed record JobFilter
{
    public string? JobName { get; init; }
    public JobState? State { get; init; }
    public string? Queue { get; init; }
    public string? RecurringJobName { get; init; }
    public string? NodeId { get; init; }
    public DateTimeOffset? CreatedAtOrAfter { get; init; }
    public DateTimeOffset? CreatedBefore { get; init; }
}
```

```csharp
// Move a reminder and change its text before it runs
if (!await jobs.UpdateAsync(id, runAt: meeting.Start.AddMinutes(-15), payload: new ReminderPayload(meeting.Id, "Room changed")))
{
    // already started or finished: nothing changed
}

// Run a recurring job now and wait for its outcome (Quartz TriggerJobAndWait)
var run = await jobs.WaitForCompletionAsync(await jobs.TriggerRecurringAsync("nightly-report"), TimeSpan.FromMinutes(5));
if (run is { State: JobState.Succeeded }) { /* ... */ }

// After an incident: cancel what is still waiting, re-run what succeeded with bad data
await jobs.CancelManyAsync(new JobFilter { JobName = "send-newsletter", State = JobState.Enqueued });
await jobs.RetryManyAsync(new JobFilter { JobName = "import-catalog", State = JobState.Succeeded, CreatedAtOrAfter = since });
```

Semantics:

- `UpdateAsync`: only a `Scheduled` or `Enqueued` job; returns false otherwise (started, finished, unknown). Null leaves a field as it is. The payload is checked against the job's payload type, like `EnqueueAsync<TJob>`; a `JsonElement` is taken as JSON. A due time in the past makes the job due now. Audited (`update`). New `CronlynAction.Update` (`jobs:write`), so rules can tell it from a schedule change.
- `WaitForCompletionAsync`: returns the job once it is finished (`Succeeded`, `Skipped`, `Expired`, `Cancelled`, `DeadLettered`), or when `timeout` elapses, in whatever state it is then; null when the job does not exist (or was deleted meanwhile). A job waiting for a retry is not finished. It reads the storage at the node polling interval through `TimeProvider`, so it sees jobs run by any node, and tests drive it with `FakeTimeProvider`. A timeout is not an exception: the caller reads `State`. New `JobExecution.IsFinished`.
- `RetryAsync`: any finished state, not only `DeadLettered`; returns false for a job still waiting or running, or unknown. Same rules as today: same id, fresh retry budget, `Attempt` keeps counting, audited `retry`. A replayed job has no time-to-live left (an expired job would expire again at once). Dashboard label: **Retry** for dead-lettered, **Run again** for the other finished states.
- Bulk: `RetryManyAsync` without `State` keeps replaying dead-lettered jobs (today's behaviour); `CancelManyAsync` without `State` cancels every waiting and running job that matches, and refuses a finished `State` (`ArgumentException`); `DeleteManyAsync` without `State` deletes any state. `CancelManyAsync` and `DeleteManyAsync` refuse an empty filter (`ArgumentException`): "everything" must be spelled out. Each job gets its own audit entry. Tags and metadata filters from the EVENTS area extend `JobFilter`.
- `QueryJobsAsync`: newest first (creation time, then id), at most `limit` (1 to 500) per page, cursor from the previous page. `JobFilter`, `Page<T>`, `CancelResult`, `JobExecution`, `RecurringJob` and `NodeInfo` stay public as read models in the `Cronlyn` namespace even if the storage layer goes internal (review #1); storage-only fields (`RetryBudgetStart`, `CodeCron`, ...) go internal with it.

**Rejected:** `RescheduleAsync` plus `UpdatePayloadAsync` (two methods for one "change a pending job" operation; TickerQ has both and Debounce already updates both at once); a `TimeSpan delay` overload of `UpdateAsync` (`clock.GetUtcNow() + delay`); `TriggerJobAndWaitAsync` (composition of two calls); `TimeoutException` on a wait (a timeout is an expected outcome, and the HTTP and MCP waits answer the same way); `RequeueAsync` next to `RetryAsync` (one way to run a finished job again); `States` collections on `JobFilter` (one state covers the dashboard, MCP and API filters).

## 4. Pause with a reason

```csharp
await jobs.PauseQueueAsync("emails", reason: "Mail provider outage, INC-4521");
await jobs.PauseRecurringAsync("nightly-report", reason: "Waiting for the schema migration");
```

- Optional, at most 500 characters (`ArgumentException` beyond), trimmed; resuming clears it.
- Stored with the pause: `RecurringJob.PauseReason` (one more column / hash field; who and when are the existing `UpdatedBy` and `UpdatedAt`), and the queue's stored value becomes `{ paused, reason, by, at }` (no schema change; the old `True`/`False` values still read). `QueueStatus(string Name, bool IsPaused, string? PauseReason, string? PausedBy, DateTimeOffset? PausedAt)`.
- Shown: the dashboard's recurring job page and queues panel ("Paused by `alice@example.com` 2 h ago: Mail provider outage, INC-4521"), with a reason field next to **Pause**; MCP `list_recurring_jobs`, `list_queues`, `get_health`, and the `Paused`/`QueuePaused` findings of `diagnose_job`; the API's matching routes. Redacted like any text that leaves Cronlyn.
- Audited: the reason is in the entry's arguments, for code, dashboard, MCP and API.

## 5. Delegate jobs

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddJob("purge-temp-files", async (JobContext context, CancellationToken cancellationToken) =>
        await context.Services.GetRequiredService<ITempStore>().PurgeAsync(cancellationToken),
        job => job.RunOn("0 3 * * *"));

    cronlyn.AddJob("send-sms", async (SmsPayload payload, JobContext context, CancellationToken cancellationToken) =>
        await context.Services.GetRequiredService<ISmsSender>().SendAsync(payload.To, payload.Text, cancellationToken),
        job => job.RateLimit(100, per: TimeSpan.FromMinutes(1)));
});

await jobs.EnqueueAsync("send-sms", new SmsPayload("+3247...", "Your code is 4821"));
```

```csharp
// CronlynBuilder (core)
public CronlynBuilder AddJob(string name, Func<JobContext, CancellationToken, Task> handler, Action<JobBuilder>? configure = null);
public CronlynBuilder AddJob<TPayload>(string name, JsonTypeInfo<TPayload> payloadTypeInfo, Func<TPayload, JobContext, CancellationToken, Task> handler, Action<JobBuilder<TPayload>>? configure = null);

// Emitted by the source generator, once per payload type used in a delegate job of the project
public static CronlynBuilder AddJob(this CronlynBuilder builder, string name, Func<SmsPayload, JobContext, CancellationToken, Task> handler, Action<JobBuilder<SmsPayload>>? configure = null)
    => builder.AddJob(name, CronlynJsonMetadata.Get<SmsPayload>(), handler, configure);
```

- **NativeAOT without reflection or interceptors.** The generator finds `AddJob("...", (T payload, JobContext context, CancellationToken cancellationToken) => ...)` calls by their syntax, adds `T` to the project's generated JSON metadata (the one `[CronlynJob]` classes use) and emits a typed `AddJob` overload for it. Core has no applicable overload without a `JsonTypeInfo`, so the generated one is picked. A job without a payload needs no generated code. Interceptors were rejected: the trim analyzer would still see the original call.
- **The lambda declares its parameter types**; otherwise the generator cannot see the payload type. New analyzer **`CRN040`** (error): "A delegate job's lambda must declare its parameter types: (TPayload payload, JobContext context, CancellationToken cancellationToken)". `CRN001` (duplicate name) covers delegate jobs with a literal name too, and `CRN010` their cron.
- **Same job in every other respect**: same options (`JobBuilder`), retries, limits, queues, roles, dashboard, MCP, metrics. Services come from `context.Services`, the execution's DI scope (already on `JobContext`).
- **Relation to `[CronlynJob]` classes**: a class job is the default (constructor injection, a type for `EnqueueAsync<TJob>`, chains, results, analyzer CRN031). A delegate job is for small leaf jobs: no result, not usable in `Chain().Then<T>()`, enqueued by name, its payload checked at runtime rather than at compile time. jobs.md says so in one table.
- The by-name `EnqueueAsync`/`ScheduleAsync` take `object? payload` (was `JsonElement?`), serialized with the job's registered `JsonTypeInfo`; a `JsonElement` is taken as JSON. One overload per operation, typed or not.

**Rejected:** service parameters in the lambda, minimal-API style (needs a generated adapter per call site; `context.Services` covers it; can come later without a break); `Func<TPayload, ..., Task<TResult>>` (a delegate cannot be named in a chain, so its result has no reader); reflection over `Delegate` (not AOT-safe).

## 6. Queues per node

```csharp
cronlyn.Queues = ["critical", "default", "bulk"];   // priority, as today
cronlyn.Node.Queues = ["bulk"];                       // this node only claims "bulk"
```

```csharp
public sealed class NodeOptions
{
    public IReadOnlyList<string>? Queues { get; set; } // NEW: null (default) = every queue the node knows
}
```

- A filter, not a second priority: the node claims only the queues listed, in the priority order of `cronlyn.Queues`. One place decides priority, one decides who serves what.
- An empty list stops the app at startup ("A node with no queues runs no job: use AddCronlynClient"). A queue the app does not know is accepted (the node may serve jobs registered elsewhere).
- Roles stay what they are: a requirement of a job ("needs a GPU node"). Queues per node partition capacity ("these nodes serve bulk work"). storage-and-clustering.md gives one sentence on which to use when.
- `NodeInfo.Queues` stores the queues each node claims (one more column / hash field), so `list_nodes` shows them and the diagnosis's `NoLiveNode` check also fires when no live node serves the job's queue.

**Rejected:** per-node queue order (a second priority mechanism, conflicts with `cronlyn.Queues`); `job.RequireQueue...` (already `job.Queue`).

## 7. Clear startup errors and entry point names

Every `Map*` checks its registration first and throws `InvalidOperationException` naming the missing call, the way `AddFanOut` does:

| Call | Missing | Message |
| --- | --- | --- |
| any `MapCronlyn*` | `AddCronlyn` / `AddCronlynClient` | `Cronlyn is not registered: call builder.Services.AddCronlyn(...) before app.MapCronlynDashboard().` (the method's name) |
| `MapCronlynDashboard` | `AddDashboard` | `The Cronlyn dashboard is not registered: call cronlyn.AddDashboard() in AddCronlyn.` |
| `MapCronlynMcp` | `AddMcp` | `The Cronlyn MCP server is not registered: call cronlyn.AddMcp() in AddCronlyn.` |
| `MapCronlynApi` | `AddApi` | `The Cronlyn HTTP API is not registered: call cronlyn.AddApi() in AddCronlyn.` |

Naming, aligned (review #13, #14):

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddDashboard();     // BREAKING: was builder.Services.AddCronlynDashboard()
    cronlyn.AddMcp();           // BREAKING: no options left (they moved to AddSecurity); CronlynMcpOptions removed
    cronlyn.AddApi();           // NEW
    cronlyn.AddSecurity(s =>    // BREAKING: was cronlyn.Security(...)
    {
        s.ExposeJobs("send-reminder");                          // was mcp.ExposeJobs; applies to MCP and API
        s.RequireApproval(CronlynAction.Delete, CronlynAction.Retry); // was mcp.RequireApproval(tool names)
        s.MaxChangesPerMinute = 20;                             // was mcp.MaxChangesPerMinute; per caller across MCP and API
    });
});

app.MapCronlynDashboard(); // MapCronlynDashboard(string path = "/cronlyn"): one overload
app.MapCronlynMcp();       // MapCronlynMcp(string path = "/cronlyn/mcp"): parameter renamed from pattern
app.MapCronlynApi();       // MapCronlynApi(string path = "/cronlyn/api")
```

- `s.RequireApproval(params CronlynAction[] actions)` accepts every action that changes something (`Schedule`, `Update`, `Retry`, `Cancel`, `Trigger`, `Pause`, `Resume`, `ChangeSchedule`, `Delete`), so bulk tools and backfills are covered by the action they perform (review #2), and new tools are covered without a list to maintain. It applies to MCP and API callers; dashboard users and code are never held.
- `CronlynMcpOptions` disappears instead of becoming `CronlynMcpBuilder`: nothing is left in it.
- `ApprovalService.ListAsync` is removed (review #12): the API and MCP list through `QueryAsync`.

## Error codes

| Code | Change |
| --- | --- |
| `CRN-FORBIDDEN` | Renamed from `CRN-MCP-FORBIDDEN` (MCP and API) |
| `CRN-RATE-LIMITED` | Renamed from `CRN-MCP-RATE-LIMITED` |
| `CRN-APPROVAL-INVALID` | Renamed from `CRN-MCP-APPROVAL-INVALID` |
| `CRN-JOB-NOT-EXPOSED` | Renamed from `CRN-MCP-JOB-NOT-EXPOSED` |
| `CRN-NOT-FOUND` | New: no job, recurring job, queue or approval with that id or name (MCP, API) |
| `CRN-JOB-STATE` | New: the job's state does not allow the operation (retry a running job, update a started one) (MCP, API; code gets `false`) |
| `CRN-INVALID-REQUEST` | New: arguments that fail validation (MCP, API) |

reference.md is reworded: Cronlyn's refusals and failures are `CronlynException`; misuse in code (a null or empty argument) throws the usual `ArgumentException`.

## Breaking changes (for the `!` commits)

- `IJobScheduler`: `CancelAsync` returns `CancelResult`; `RetryAsync` returns `bool` and accepts every finished job; `RetryFilter` renamed `JobFilter` (+ `State`, `RecurringJobName`, `NodeId`); `GetExecutionsAsync` and `Registry` removed; by-name `EnqueueAsync`/`ScheduleAsync` take `object?`; `PauseRecurringAsync`/`PauseQueueAsync` take `reason` before the token.
- `QueueStatus` gains three members (positional record).
- Security: `cronlyn.Security` → `cronlyn.AddSecurity`; `ExposeJobs`, `RequireApproval` (now by `CronlynAction`) and `MaxChangesPerMinute` move from `AddMcp` to it; `CronlynMcpOptions` removed; `AddMcp()` takes no delegate.
- API keys: `Cronlyn.Mcp.CronlynApiKeys` → `Cronlyn.Api.CronlynApiKeys` (package `Cronlyn.Api`, referenced by `Cronlyn.Mcp`).
- Dashboard: `services.AddCronlynDashboard()` → `cronlyn.AddDashboard()`; `MapCronlynDashboard(string path = "/cronlyn")`; `MapCronlynMcp(string path = ...)`.
- Error codes: the four `CRN-MCP-*` renames.
- Storage (EF migration, Redis fields): `RecurringJob.PauseReason`, `NodeInfo.Queues`; `IJobStorage.ReplayAsync` replays every finished state; new storage calls for bulk cancel/delete and job update (shape left to implementation, contract suite on every provider).

## Open questions (with the recommended answer)

1. **Rename the `CRN-MCP-*` codes?** Recommended: yes, now (0.x). Keeping them means an HTTP caller gets `CRN-MCP-FORBIDDEN`, or two codes for one refusal.
2. **`Chain()` over the remote client?** Recommended: not in v0.2.0 (`NotSupportedException`). Doing it right means the server validating every step's job type, exposure and rules; worth a route of its own once someone asks.
3. **Expose job types to the remote client by `ExposeJobs`, or let `jobs:write` enqueue any registered type over the API?** Recommended: `ExposeJobs` for both. The server owns the list of what remote callers may create; a client is one more remote caller.
4. **`delete_jobs` and `list_audit` on MCP?** Recommended: no (see Rejected); revisit if agents need them.
5. **Page size of the API (50, like MCP) for scripts that read everything?** Recommended: 50, the same everywhere; raise it only on demand.
6. **SSE before EVENTS lands?** Recommended: wait for EVENTS rather than build a node-local stream that misses other nodes' jobs.

## Overlaps with other areas

- **SCHEDULING**: runtime schedules (several per job, created at runtime) change `ScheduleRecurringAsync`, `list_recurring_jobs`, `PUT /v1/recurring-jobs/{name}` and `schedule_job`'s arguments; the review's #6 (one upsert, no `UpdateRecurringAsync`) is assumed here. This design takes whatever shape SCHEDULING gives recurring jobs and only adds `PauseReason`.
- **EVENTS**: tags and metadata filters extend `JobFilter` (hence `list_jobs`, `GET /v1/jobs`, bulk calls); the event stream is the source of `GET /v1/events`; alert incidents become a `get_health` item kind; the dashboard's enqueue-with-payload form (if EVENTS or DASHBOARD takes it) reuses `list_job_types`'s schema and `ExposeJobs`.
- **Coordinator**: review #1 (storage internal) and #9/#10 (plumbing internal) constrain this design, which uses none of that plumbing publicly; `site/data/compare.json` rows for HTTP API, MCP tools, delegate jobs, queues per server and pause reasons.
