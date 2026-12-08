# HTTP API

`Cronlyn.Api` exposes the scheduler's operations over plain HTTP and JSON, for scripts, CI pipelines, other languages and internal tools. It does what the [dashboard](dashboard.md) and the [MCP server](mcp.md) do, with the same [permissions](security.md), the same rules per job, the same dry runs, approvals and audit log, and the same error codes. It is described by an OpenAPI document, and it works in NativeAOT apps. To follow jobs live, open the [event stream](#event-stream): `GET /v1/events` pushes every job state change of the cluster as Server-Sent Events, and resumes after a disconnect. For SaaS webhooks, which send their own JSON and signatures, `Cronlyn.Api` also maps [webhook triggers](integrations.md#trigger-a-job-from-a-webhook).

```bash
dotnet add package Cronlyn.Api
```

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
app.MapCronlynApi(); // MapCronlynApi(string path = "/cronlyn/api")
```

```bash
curl -X POST https://jobs.example.com/cronlyn/api/v1/jobs/0193a4c2-7e1b-7d3a-9a51-4c2f0e6b8d11/retry \
  -H "X-Api-Key: $CRONLYN_KEY" -H "Content-Type: application/json" -d '{}'
```

`app.MapCronlynApi()` without `cronlyn.AddApi()` stops the app at startup with `The Cronlyn HTTP API is not registered: call cronlyn.AddApi() in AddCronlyn.`

## Authentication

Every route requires an authenticated caller: your application's default scheme (JWT bearer, for example) or a Cronlyn [API key](security.md#api-keys) sent as `Authorization: Bearer <key>` or `X-Api-Key: <key>`. Without valid credentials, the answer is HTTP 401. The MCP endpoint and the API accept the same keys.

Permissions come from [`AddSecurity`](security.md). Without it, any authenticated caller has `jobs:read` only: it can look, not touch.

## Routes

Routes live under the API's path and a version, `/cronlyn/api/v1`. Each route has its own operation id (in the OpenAPI document and the audit log): the name of the MCP tool that does the same thing, where there is one. [Recurring jobs](#recurring-jobs) are addressed by their name, unique across job types.

| Route | Operation id | Permission | Does |
| --- | --- | --- | --- |
| `GET /v1/jobs` | `list_jobs` | `jobs:read` | Lists jobs, newest first; see [Filters](#filters) |
| `POST /v1/jobs` | `schedule_job` | `jobs:write` | Enqueues an [exposed](#exposed-job-types) job type now, at `runAt` or after `delaySeconds`, with its payload and `idempotencyKey`, `queue`, `tenant`, `timeToLive`, `debounce` and [`tags`](jobs.md#tags) (`"tags": { "order": "981" }`) |
| `POST /v1/jobs/batch` | `schedule_jobs` | `jobs:write` | Enqueues 1 to 1000 jobs in one transaction, all or none; see [Batch enqueue](#batch-enqueue) |
| `GET /v1/events` | `stream_events` | `jobs:read` | The job state changes of the cluster as Server-Sent Events, live; see [Event stream](#event-stream) |
| `GET /v1/jobs/{id}` | `get_job` | `jobs:read` | One job in full: state, tags, attempts (each with its [run report](jobs.md#run-report): summary and metrics), schedule, result; `?wait=` (seconds, at most 60) answers once it is finished or when the wait is over |
| `PATCH /v1/jobs/{id}` | `update_job` | `jobs:write` | Moves a job that has not started (`runAt`) and/or replaces its payload; a new payload only for an [exposed](#exposed-job-types) job type |
| `DELETE /v1/jobs/{id}` | `delete_job` | `jobs:delete` | Deletes a job |
| `POST /v1/jobs/{id}/retry` | `retry_job` | `jobs:write` | Runs a finished job again |
| `POST /v1/jobs/{id}/cancel` | `cancel_job` | `jobs:write` | Cancels a job; the answer says `Cancelled`, `Requested`, `AlreadyFinished` |
| `GET /v1/jobs/{id}/logs` | `get_execution_logs` | `jobs:read` | Its log lines, oldest first, secrets redacted |
| `GET /v1/jobs/{id}/explanation` | `explain_failure` | `jobs:read` | Why it failed ([failure diagnosis](mcp.md#failure-diagnosis)) |
| `GET /v1/jobs/{id}/diagnosis` | `diagnose_job` | `jobs:read` | Why it has not run ([diagnosis](execution.md#why-didnt-a-job-run)) |
| `POST /v1/jobs/retry` | `retry_jobs` | `jobs:write` | Runs again the finished jobs that match a filter; see [Bulk routes](#bulk-routes) |
| `POST /v1/jobs/cancel` | `cancel_jobs` | `jobs:write` | Cancels the waiting and running jobs that match a filter |
| `POST /v1/jobs/delete` | `delete_jobs` | `jobs:delete` | Deletes the jobs that match a filter |
| `GET /v1/job-types` | `list_job_types` | `jobs:read` | The registered job types, whether they are exposed, their own retention and their payload's JSON schema |
| `GET /v1/job-types/{name}/diagnosis` | `diagnose_job_type` | `jobs:read` | Why a job name has not run |
| `GET /v1/recurring-jobs` | `list_recurring_jobs` | `jobs:read` | Lists the [recurring jobs](#recurring-jobs), ordered by name, a page at a time; `?jobName=` keeps one job type's |
| `GET /v1/recurring-jobs/{name}` | `get_recurring_job` | `jobs:read` | One recurring job: job type, schedule, payload, source, pause, next due time |
| `PUT /v1/recurring-jobs/{name}` | `schedule_recurring_job` | `jobs:write` | Creates or replaces a recurring job of an [exposed](#exposed-job-types) job type: 201 when created, 200 otherwise, with `change` |
| `DELETE /v1/recurring-jobs/{name}` | `remove_recurring_job` | `jobs:write` | Removes a recurring job added at runtime; one declared in code or configuration is refused |
| `POST /v1/recurring-jobs/{name}/preview` | `preview_recurring_job` | `jobs:read` | Its next occurrences, calendars applied, or those of a schedule not stored yet |
| `POST /v1/recurring-jobs/{name}/trigger` | `trigger_job` | `jobs:write` | Runs it now |
| `POST /v1/recurring-jobs/{name}/pause` | `pause_job` | `jobs:write` | Pauses it, with an optional `reason` |
| `POST /v1/recurring-jobs/{name}/resume` | `resume_job` | `jobs:write` | Resumes it |
| `POST /v1/recurring-jobs/{name}/backfill` | `backfill_job` | `jobs:write` | Creates the missing executions of a past range |
| `GET /v1/queues` | `list_queues` | `jobs:read` | The queues, waiting jobs, pauses |
| `POST /v1/queues/{name}/pause` | `pause_queue` | `jobs:write` | Pauses a queue, with an optional `reason` |
| `POST /v1/queues/{name}/resume` | `resume_queue` | `jobs:write` | Resumes it |
| `GET /v1/nodes` | `list_nodes` | `jobs:read` | The nodes, their roles, queues and running jobs |
| `GET /v1/health` | `get_health` | `jobs:read` | What needs attention, most serious first: the jobs whose [alert rules](alerts.md#what-alerts) are broken (failing, slow, a missed deadline, no recent success), then the rest of [health](mcp.md#health) |
| `GET /v1/approvals` | `list_approvals` | `jobs:read` | Approval requests |
| `POST /v1/approvals/{id}/approve` | `approve` | `approvals:decide` | Approves a request ([four-eyes](security.md#four-eyes-approvals) holds) |
| `POST /v1/approvals/{id}/reject` | `reject` | `approvals:decide` | Rejects a request |
| `GET /v1/audit` | `list_audit` | `audit:read` | The audit log, newest first; filters `actor`, `source`, `action`, `target`, `atOrAfter`, `before` |
| `GET /v1/openapi.json` | | any | The OpenAPI document |

[Rules for single jobs](security.md#rules-for-single-jobs) apply to every route: a job a rule refuses is left out of lists and bulk routes, and a call on it is refused with `CRN-FORBIDDEN`.

## Versions

The version is part of the path. Until Cronlyn 1.0, `/v1` can still change in a release, and the release notes say how. From 1.0 on, `/v1` only grows (new routes, new optional fields), and a breaking change comes as `/v2`, mapped next to `/v1`.

## Filters

Every route that selects jobs (`GET /v1/jobs` and the [bulk routes](#bulk-routes)) takes the same filter, with the names of `JobFilter` in camelCase: `jobName`, `state`, `queue`, `nodeId`, `recurringJobName`, `tags`, `createdAtOrAfter` (included) and `createdBefore` (excluded). In a query string: `GET /v1/jobs?jobName=import-catalog&state=Succeeded&createdAtOrAfter=2026-12-04T00:00:00Z`; in a body, the same names as JSON members. Names and queues match exactly, and the criteria combine.

[Tags](jobs.md#tags) are `tag=key:value` in a query string, once per tag (`GET /v1/jobs?tag=order:981&tag=region:eu`), and an object of string pairs in a body (`{"tags": {"order": "981"}}`). A job matches when it carries every one of them, key and value matching exactly, case included. A `tag` without a `:` is refused with `CRN-INVALID-REQUEST`.

## Pages

Lists answer one page at a time, 50 items by default (`?limit=` from 1 to 500), with the cursor of the next page:

```json
{ "items": [ ... ], "nextCursor": "eyJ0IjoiMjAyNi0xMi0wNFQxMDowMDowMFoiLCJpZCI6IjAxOTNhNGMyIn0" }
```

Pass it back as `?cursor=` for the next page; `nextCursor` is null on the last one. Cursors are opaque: do not build or change them.

## Event stream

`GET /v1/events` keeps the connection open and sends each job state change as a [Server-Sent Event](https://html.spec.whatwg.org/multipage/server-sent-events.html), whichever node made it. `curl -N` and the browser's `EventSource` read it:

```bash
curl -N "https://jobs.example.com/cronlyn/api/v1/events?jobName=import-order" -H "X-Api-Key: $CRONLYN_KEY"
```

```text
id: 1764925205000.0193a4c27e1b7d3a9a514c2f0e6b8d11.1.Started
event: job
data: {"kind":"Started","jobId":"0193a4c27e1b7d3a9a514c2f0e6b8d11","jobName":"import-order","at":"2026-12-05T09:00:05+00:00","queue":"default","attempt":1,"tags":{"order":"981"}}

id: 1764925207000.0193a4c27e1b7d3a9a514c2f0e6b8d11.1.Succeeded
event: job
data: {"kind":"Succeeded","jobId":"0193a4c27e1b7d3a9a514c2f0e6b8d11","jobName":"import-order","at":"2026-12-05T09:00:07+00:00","queue":"default","attempt":1,"outcome":"Succeeded","tags":{"order":"981"}}
```

- **Events.** Each event is `event: job`, and its `data` is a [job event](execution.md#job-events) in JSON, members in camelCase, absent when null: `kind` (`Started`, `Succeeded`, `RetryScheduled`, `DeadLettered`, `Cancelled`, `Skipped`, `Expired`), `jobId`, `jobName`, `at`, `queue`, `tenant`, `recurringJobName`, `attempt` (0 for a job that never started), `outcome`, `nextAttemptAt` (for `RetryScheduled`), `exceptionType`, `exceptionMessage` (secrets redacted), `errorCode` and `tags`. Jobs enqueued, updated or deleted send no event. A failed attempt's event is the one decided when it ended, stored with the attempt: retrying a dead-lettered job by hand does not turn its `DeadLettered` into a `RetryScheduled`. Known limit: a job cancelled or expired before it ever started has no attempt to keep its event on, so retrying it by hand removes its `Cancelled` or `Expired` event from later reads and resumes (clients connected at the time did receive it).
- **Filters.** `jobId`, `jobName`, `queue`, `tenant` and `tag=key:value` (repeatable), matched exactly as in [Filters](#filters). [Rules for single jobs](security.md#rules-for-single-jobs) leave out the jobs they refuse to the caller for `Read`; `JobTarget.Tenant` carries the job's tenant.
- **Start and resume.** A new stream starts now: it sends no past change. Each event's `id` is a cursor; a client that reconnects with it in `Last-Event-ID` (as `EventSource` does) or `?after=` gets every later change the storage still holds, once, then the live ones. Retention deletes old jobs and their changes with them. A malformed cursor is refused with `400 CRN-INVALID-REQUEST`.
- **Latency and clocks.** Each node reads the changes from the storage once a second, with one read shared by all its streams, so a change arrives within about a second. Each read starts 5 seconds before the previous one, so a change written by a node whose clock is up to 5 seconds behind still arrives, once; keep the nodes' clocks synchronized.
- **Idle streams.** A comment line `: ping` every 15 seconds keeps proxies from closing a quiet stream. A client too slow to read 10,000 changes behind is disconnected and resumes from its last id.
- **Storage.** The in-memory storage and EF Core (PostgreSQL, SQL Server, SQLite, MySQL) read the changes from the attempts and jobs they already store; the EF Core indexes are in [EF Core migrations](storage-and-clustering.md#ef-core-migrations). Redis keeps an index of its own, the sorted set `{cronlyn}:changes` (one member per change, scored by its time), written by the same Lua script as the change it records and trimmed with the jobs retention deletes; see [Redis Cluster, Sentinel and TLS](storage-and-clustering.md#redis-cluster-sentinel-and-tls).

## Changes, dry runs and approvals

A route that changes something takes its arguments as a JSON body, with the names the MCP tool uses, plus two optional fields:

```json
{ "reason": "Mail provider outage, INC-4521", "dryRun": true }
```

- **`Content-Type: application/json` is required** (HTTP 415 otherwise), even for an empty body `{}`, so a form on another site cannot call the API in the name of a signed-in user. `DELETE /v1/jobs/{id}` takes `?dryRun=true` and `?approvalRequestId=` in the query instead.
- **Unknown members are refused** with `CRN-INVALID-REQUEST` (HTTP 400): a typo such as `jobNmae` must not widen a filter to every job.
- **`dryRun: true`** changes nothing and answers 200 with `valid`, `errors` and what the call would do: the next occurrences of a schedule, the new due time of `update_job`, the jobs a bulk route would change. An invalid dry run is still a 200, with `valid: false`.
- **Approvals.** When the security [requires approval](mcp.md#human-approval) for the action, the call changes nothing and answers HTTP 202 with `approvalRequestId`. Once a person approves the request, send the same request again with `approvalRequestId`. The request must come from the same caller, with the same route and arguments, and an approval is good for one call. An approval asked through MCP is not good for the API, and the other way round.
- **Change cap.** `s.MaxChangesPerMinute` counts each caller's changes across the API and MCP together, one per job a bulk route changes and one per [batch](#batch-enqueue); a call over the cap answers HTTP 429 with `Retry-After`.

## Batch enqueue

`POST /v1/jobs/batch` enqueues up to 1000 jobs in one request and one transaction: every job is stored, or none is.

```bash
curl -X POST https://jobs.example.com/cronlyn/api/v1/jobs/batch \
  -H "X-Api-Key: $CRONLYN_KEY" -H "Content-Type: application/json" \
  -d '{"jobs": [{"jobName": "import-order", "payload": {"orderId": 981}, "idempotencyKey": "order-981"},
               {"jobName": "import-order", "payload": {"orderId": 982}, "idempotencyKey": "order-982"}]}'
# 201 {"dryRun": false, "jobs": [{"id": "…", "created": true}, {"id": "…", "created": true}]}
```

- **Each item takes the members of `POST /v1/jobs`**: `jobName`, `payload`, `runAt` or `delaySeconds`, `idempotencyKey`, `queue`, `tenant`, `timeToLive`, `debounce` and `tags`. Any other member is refused.
- **All or nothing.** Every job is checked before any is stored: exposed job type, `Authorize` rules, payload against its type, tags, due time. One invalid job refuses the whole batch, and the problem's `detail` starts with its index: `jobs[3]: ...` with `CRN-INVALID-REQUEST` (HTTP 400), or `CRN-JOB-NOT-EXPOSED` (HTTP 403) for a job type that is not [exposed](#exposed-job-types).
- **The answer** is HTTP 201 with one entry per job, in request order. A job whose `idempotencyKey` is already stored answers that job's id with `"created": false`, so retrying a whole batch is safe.
- **1 to 1000 jobs**, the bound of a backfill; an empty list or a longer one is refused with `CRN-INVALID-REQUEST`.
- **One call.** A batch counts as one change toward `MaxChangesPerMinute`, writes one audit entry with the action `schedule_jobs` (its result lists the job ids), and needs one approval when the security holds `Schedule` for approval.
- **`dryRun: true`** checks every job and answers HTTP 200 with `"created": true` and no `id` for each, storing nothing.

## Recurring jobs

A recurring job is one schedule of a job type, with its own name, payload and [schedule](scheduling.md#the-recurringschedule-record). `PUT` creates it or replaces every field, last write wins:

```bash
curl -X PUT https://jobs.example.com/cronlyn/api/v1/recurring-jobs/sync-customer-42 \
  -H "X-Api-Key: $CRONLYN_KEY" -H "Content-Type: application/json" \
  -d '{"jobName":"sync-customer","schedule":{"cron":"0 6 * * 1-5","timeZone":"Europe/Brussels","skipOn":"be-holidays"},"payload":{"customerId":42}}'
```

```json
{ "dryRun": false, "valid": true, "errors": [], "jobId": null, "nextOccurrences": [ ... ], "change": "created" }
```

- The answer is 201 with `"change": "created"` for a new recurring job, and 200 with `updated` or `unchanged` otherwise; `unchanged` writes nothing and records nothing in the audit log. `dryRun: true` changes nothing and lists the next 5 occurrences.
- The body takes `jobName` (an [exposed](#exposed-job-types) job type), `schedule` and `payload`, plus `dryRun` and `approvalRequestId`. A new recurring job needs the action `Schedule`, a change `ChangeSchedule`; both are `jobs:write`, and [rules](security.md#rules-for-single-jobs) see the recurring job's name.
- A name that already runs another job type is refused with `CRN-RECURRING-CONFLICT` (409); an invalid schedule with `CRN-SCHED-INVALID` (400), naming the field; a schedule member Cronlyn does not know with `CRN-INVALID-REQUEST`.
- `DELETE` removes a recurring job [added at runtime](scheduling.md#code-configuration-and-runtime) (the action `Unschedule`, `jobs:write`); its executions stay. One declared in code or configuration is refused with `CRN-RECURRING-DECLARED` (409): the next start would bring it back, so pause it instead. An unknown name is `CRN-NOT-FOUND` (404). `?dryRun=true` says whether it would be removed.
- `GET /v1/recurring-jobs` answers [pages](#pages) of items with `name`, `jobName`, `schedule`, `payload` (for callers with `jobs:write`), `source` (`Code`, `Configuration` or `Runtime`), `isPaused`, `pauseReason`, `pausedBy`, `pausedAt`, `createdAt`, `lastOccurrence`, `nextDueAt` (null once it has [ended](scheduling.md#start-end-and-a-maximum-number-of-occurrences)), `occurrenceCount`, `updatedAt` and `updatedBy`. `GET /v1/recurring-jobs/{name}` answers one.
- `POST /v1/recurring-jobs/{name}/pause` (with an optional `reason`) and `/resume` act on that recurring job only, not on the other recurring jobs of its job type.
- `POST /v1/recurring-jobs/{name}/preview` is a read (`jobs:read`): `{"count": 10}` lists the next occurrences of the stored recurring job, and `{"jobName": "sync-customer", "schedule": {...}, "count": 10}` those of a schedule not stored yet, both with the calendars applied. `count` is 5 by default, at most 100.

## Bulk routes

`POST /v1/jobs/retry`, `/cancel` and `/delete` take a [filter](#filters) and change at most 50 jobs per call, oldest first. The answer lists the ids changed and `nextCursor`: send the same request with `cursor` set to it until it is null. The cursor remembers where the walk is and the time of the first call (later jobs are left out), so a job is changed once, even when it still matches afterwards (a replayed job that fails again, a running job asked to cancel, a job a rule refuses). Each request takes a bounded time, however many jobs match. A filter without any criterion is refused with `CRN-INVALID-REQUEST`, and `retry` without a `state` runs again the dead-lettered jobs. See [Execution](execution.md#change-many-jobs-at-once).

## Exposed job types

`POST /v1/jobs` and `POST /v1/jobs/batch` only accept the job types listed with `s.ExposeJobs(...)`, the list MCP uses, and `PATCH /v1/jobs/{id}` only changes the payload of a job of one of these types. Any other is refused with `CRN-JOB-NOT-EXPOSED`; moving the job with `runAt` alone works for every type. Every job can still be read. The list is the same for every caller; to keep a job type away from agents while a backend service may enqueue it, add a rule on the caller: `s.Authorize((user, action, job) => action != CronlynAction.Schedule || job.Name != "charge-order" || user.Identity?.Name == "api-key:billing-service")`.

## Errors

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details (`application/problem+json`) carrying the Cronlyn [error code](reference.md#errors) and its fix:

```json
{
  "type": "https://cronlyn.dev/errors/CRN-FORBIDDEN",
  "title": "Forbidden",
  "status": 403,
  "detail": "'retry_job' needs the permission 'jobs:write', which this caller does not have.",
  "code": "CRN-FORBIDDEN",
  "fix": "Give the caller 'jobs:write': map one of its roles, scopes or claims, or its API key, to CronlynPermissions.JobsWrite in cronlyn.AddSecurity(...).",
  "instance": "/cronlyn/api/v1/jobs/0193a4c2-7e1b-7d3a-9a51-4c2f0e6b8d11/retry"
}
```

| Status | Codes |
| --- | --- |
| 400 | `CRN-INVALID-REQUEST`, `CRN-BACKFILL-RANGE`, `CRN-SCHED-INVALID` |
| 401 | No valid credentials (no body) |
| 403 | `CRN-FORBIDDEN`, `CRN-JOB-NOT-EXPOSED`, `CRN-APPROVAL-FORBIDDEN` |
| 404 | `CRN-NOT-FOUND` |
| 409 | `CRN-JOB-STATE`, `CRN-APPROVAL-INVALID`, `CRN-RECURRING-CONFLICT`, `CRN-RECURRING-DECLARED` |
| 415 | A change not sent as JSON |
| 422 | Any other Cronlyn error |
| 429 | `CRN-RATE-LIMITED`, with `Retry-After` |

When `RetryAsync` or `UpdateAsync` has nothing to do, the API reads the job once to answer 404 (`CRN-NOT-FOUND`) or 409 (`CRN-JOB-STATE`). Every refusal is recorded in the audit log, read routes included.

## Audit log and secrets

Every change and every refusal is recorded with the caller's identity (the user name, or `api-key:<name>`), the source `api`, the operation id as the action, the arguments and the result; the operation underneath records its own entry too (`retry`, `pause`...), as for MCP. Secrets are redacted the same way as in the [MCP server](mcp.md#secret-redaction): logs, attempt errors, results, explanations, audit arguments and pause reasons. Payloads are shown only to callers with `jobs:write` ([Payloads](security.md#payloads)).

## OpenAPI

`GET /cronlyn/api/v1/openapi.json` is the OpenAPI 3.1 document of the API, built by Cronlyn from its routes (so it needs no OpenAPI package and works in NativeAOT apps): give it to a client generator, Scalar or Swagger UI, or an agent. It needs an authenticated caller, like every route.

## Remote client

An application in [client mode](storage-and-clustering.md#client-mode) can enqueue and manage jobs through the API instead of the database, so it needs no storage credentials at all:

```csharp
builder.Services.AddCronlynClient(cronlyn =>
{
    cronlyn.UseApi(new Uri("https://jobs.example.com/cronlyn/api"), api => api.ApiKey = builder.Configuration["Cronlyn:ApiKey"]);
    cronlyn.AddGeneratePdfJob();
});
```

`IJobScheduler` then works over HTTP: `EnqueueAsync<GeneratePdf>(payload)` serializes the payload with the job's generated JSON metadata and calls `POST /v1/jobs`, and [`EnqueueManyAsync`](scheduling.md#run-many-at-once) sends its whole batch in one `POST /v1/jobs/batch`. The server's errors come back as the same `CronlynException`, with their code and fix. For a bearer token, service discovery or your own handlers, give Cronlyn the `HttpClient` to use:

```csharp
cronlyn.UseApi(new Uri("https+http://jobs/cronlyn/api"), api =>
    api.HttpClient = services => services.GetRequiredService<IHttpClientFactory>().CreateClient("cronlyn"));
```

- The server decides what the client may do: its key needs `jobs:write`, and every job type it enqueues must be exposed on the server (`s.ExposeJobs`).
- When the server holds a call for approval, the client throws a `CronlynException` with code `CRN-APPROVAL-REQUIRED` and its `ApprovalRequestId`; once a person approves it, nothing more is needed from the client side but calling again is not possible through `IJobScheduler`, so held actions are best left to people. Over the change cap, it throws `CRN-RATE-LIMITED` and does not retry by itself.
- Bulk calls (`RetryManyAsync`, `CancelManyAsync`, `DeleteManyAsync`) follow the cursor until the end. `WaitForCompletionAsync` repeats `?wait=60` until its timeout.
- Recurring jobs work over HTTP: `AddOrUpdateRecurringAsync` (`PUT`), `RemoveRecurringAsync` (`DELETE`, false for an unknown name), `GetRecurringJobAsync`, `QueryRecurringJobsAsync`, `GetNextOccurrencesAsync` (the preview route), and pause, resume, trigger and backfill. The job types it schedules must be exposed on the server, and the errors are those a node throws (`CRN-RECURRING-CONFLICT`, `CRN-RECURRING-DECLARED`, `CRN-SCHED-INVALID`).
- `Chain()`, `WaitUntilIdleAsync` and `GetThroughputAsync` are not available over HTTP and throw `NotSupportedException`. Over HTTP, enqueueing cannot join your database transaction.
- A client over HTTP declares no recurring job: `RunOn` and `AddRecurringJobs` belong to the nodes; it adds recurring jobs at runtime only.
- `UseApi` is for client mode only: in `AddCronlyn`, it stops the app at startup. An application that uses `UseApi` cannot map the HTTP API itself: `app.MapCronlynApi()` stops it at startup with `MapCronlynApi needs storage: this application sends its jobs to another Cronlyn API with UseApi.`
