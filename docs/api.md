# HTTP API

`Cronlyn.Api` exposes the scheduler's operations over plain HTTP and JSON, for scripts, CI pipelines, other languages and internal tools. It does what the [dashboard](dashboard.md) and the [MCP server](mcp.md) do, with the same [permissions](security.md), the same rules per job, the same dry runs, approvals and audit log, and the same error codes. It is described by an OpenAPI document, and it works in NativeAOT apps.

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

Routes live under the API's path and a version, `/cronlyn/api/v1`. Each route's operation id (in the OpenAPI document and the audit log) is the name of the MCP tool that does the same thing.

| Route | Operation id | Permission | Does |
| --- | --- | --- | --- |
| `GET /v1/jobs` | `list_jobs` | `jobs:read` | Lists jobs, newest first; filters `name`, `state`, `queue`, `node`, `from`, `to` (creation time, `to` excluded) |
| `POST /v1/jobs` | `schedule_job` | `jobs:write` | Enqueues an [exposed](#exposed-job-types) job type now, at `runAt` or after `delaySeconds`, with its payload and `idempotencyKey`, `queue`, `tenant`, `timeToLive`, `debounce` |
| `GET /v1/jobs/{id}` | `get_job` | `jobs:read` | One job in full; `?wait=` (seconds, at most 60) answers once it is finished or when the wait is over |
| `PATCH /v1/jobs/{id}` | `update_job` | `jobs:write` | Moves a job that has not started (`runAt`) and/or replaces its payload |
| `DELETE /v1/jobs/{id}` | `delete_job` | `jobs:delete` | Deletes a job |
| `POST /v1/jobs/{id}/retry` | `retry_job` | `jobs:write` | Runs a finished job again |
| `POST /v1/jobs/{id}/cancel` | `cancel_job` | `jobs:write` | Cancels a job; the answer says `Cancelled`, `Requested`, `AlreadyFinished` |
| `GET /v1/jobs/{id}/logs` | `get_execution_logs` | `jobs:read` | Its log lines, oldest first, secrets redacted |
| `GET /v1/jobs/{id}/explanation` | `explain_failure` | `jobs:read` | Why it failed ([failure diagnosis](mcp.md#failure-diagnosis)) |
| `GET /v1/jobs/{id}/diagnosis` | `diagnose_job` | `jobs:read` | Why it has not run ([diagnosis](execution.md#why-didnt-a-job-run)) |
| `POST /v1/jobs/retry` | `retry_jobs` | `jobs:write` | Runs again the finished jobs that match a filter; see [Bulk routes](#bulk-routes) |
| `POST /v1/jobs/cancel` | `cancel_jobs` | `jobs:write` | Cancels the waiting and running jobs that match a filter |
| `POST /v1/jobs/delete` | `delete_jobs` | `jobs:delete` | Deletes the jobs that match a filter |
| `GET /v1/job-types` | `list_job_types` | `jobs:read` | The registered job types, whether they are exposed, and their payload's JSON schema |
| `GET /v1/job-types/{name}/diagnosis` | `diagnose_job` | `jobs:read` | Why a job name has not run |
| `GET /v1/recurring-jobs` | `list_recurring_jobs` | `jobs:read` | The recurring jobs, with their next runs and pauses |
| `PUT /v1/recurring-jobs/{name}` | `schedule_job` | `jobs:write` | Gives a registered job type a recurring schedule, or changes it |
| `POST /v1/recurring-jobs/{name}/trigger` | `trigger_job` | `jobs:write` | Runs it now |
| `POST /v1/recurring-jobs/{name}/pause` | `pause_job` | `jobs:write` | Pauses it, with an optional `reason` |
| `POST /v1/recurring-jobs/{name}/resume` | `pause_job` | `jobs:write` | Resumes it |
| `POST /v1/recurring-jobs/{name}/backfill` | `backfill_job` | `jobs:write` | Creates the missing executions of a past range |
| `GET /v1/queues` | `list_queues` | `jobs:read` | The queues, waiting jobs, pauses |
| `POST /v1/queues/{name}/pause` | `pause_queue` | `jobs:write` | Pauses a queue, with an optional `reason` |
| `POST /v1/queues/{name}/resume` | `pause_queue` | `jobs:write` | Resumes it |
| `GET /v1/nodes` | `list_nodes` | `jobs:read` | The nodes, their roles, queues and running jobs |
| `GET /v1/health` | `get_health` | `jobs:read` | What needs attention ([health](mcp.md#health)) |
| `GET /v1/approvals` | `list_approvals` | `jobs:read` | Approval requests |
| `POST /v1/approvals/{id}/approve` | `approve` | `approvals:decide` | Approves a request ([four-eyes](security.md#four-eyes-approvals) holds) |
| `POST /v1/approvals/{id}/reject` | `reject` | `approvals:decide` | Rejects a request |
| `GET /v1/audit` | `list_audit` | `audit:read` | The audit log, newest first; filters `actor`, `source`, `action`, `target`, `from`, `to` |
| `GET /v1/events` | `events` | `jobs:read` | A live stream of job events; see [Live events](#live-events) |
| `GET /v1/openapi.json` | | any | The OpenAPI document |

[Rules for single jobs](security.md#rules-for-single-jobs) apply to every route: a job a rule refuses is left out of lists and bulk routes, and a call on it is refused with `CRN-FORBIDDEN`.

## Versions

The version is part of the path. Version 1 only grows: new routes and new optional fields, never a removed or renamed one. A breaking change comes as `/v2`, mapped next to `/v1`.

## Pages

Lists answer one page at a time, at most 50 items (fewer with `?limit=`), with the cursor of the next page:

```json
{ "items": [ ... ], "nextCursor": "eyJ0IjoiMjAyNi0xMi0wNFQxMDowMDowMFoiLCJpZCI6IjAxOTNhNGMyIn0" }
```

Pass it back as `?cursor=` for the next page; `nextCursor` is null on the last one. Cursors are opaque: do not build or change them.

## Changes, dry runs and approvals

A route that changes something takes its arguments as a JSON body, with the names the MCP tool uses, plus two optional fields:

```json
{ "reason": "Mail provider outage, INC-4521", "dryRun": true }
```

- **`Content-Type: application/json` is required** (HTTP 415 otherwise), even for an empty body `{}`, so a form on another site cannot call the API in the name of a signed-in user. `DELETE /v1/jobs/{id}` takes `?dryRun=true` and `?approvalRequestId=` in the query instead.
- **`dryRun: true`** changes nothing and answers 200 with `valid`, `errors` and what the call would do: the next occurrences of a schedule, the new due time of `update_job`, the jobs a bulk route would change. An invalid dry run is still a 200, with `valid: false`.
- **Approvals.** When the security [requires approval](mcp.md#human-approval) for the action, the call changes nothing and answers HTTP 202 with `approvalRequestId`. Once a person approves the request, send the same request again with `approvalRequestId`. The request must come from the same caller, with the same route and arguments, and an approval is good for one call. An approval asked through MCP is not good for the API, and the other way round.
- **Change cap.** `s.MaxChangesPerMinute` counts each caller's changes across the API and MCP together; a call over the cap answers HTTP 429 with `Retry-After`.

## Bulk routes

`POST /v1/jobs/retry`, `/cancel` and `/delete` take a filter (`jobName`, `queue`, `state`, `createdAtOrAfter`, `createdBefore`) and change at most 50 jobs per call, oldest first. The answer lists the ids changed and `remaining`, the number of matching jobs left: call again until it is 0. Each request takes a bounded time, however many jobs match. `cancel` and `delete` refuse a filter without any criterion (HTTP 400), and `retry` without a `state` runs again the dead-lettered jobs. See [Execution](execution.md#change-many-jobs-at-once).

## Exposed job types

`POST /v1/jobs` and `PUT /v1/recurring-jobs/{name}` only accept the job types listed with `s.ExposeJobs(...)`, the list MCP uses. Any other is refused with `CRN-JOB-NOT-EXPOSED`. Every job can still be read.

## Errors

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details (`application/problem+json`) carrying the Cronlyn [error code](reference.md#errors) and its fix:

```json
{
  "type": "https://cronlyn.dev/errors/CRN-FORBIDDEN",
  "title": "Forbidden",
  "status": 403,
  "detail": "retry_job needs the permission jobs:write.",
  "code": "CRN-FORBIDDEN",
  "fix": "Map the caller's role, scope, claim or API key to jobs:write in cronlyn.AddSecurity(...).",
  "instance": "/cronlyn/api/v1/jobs/0193a4c2-7e1b-7d3a-9a51-4c2f0e6b8d11/retry"
}
```

| Status | Codes |
| --- | --- |
| 400 | `CRN-INVALID-REQUEST` (with `errors` per field), `CRN-BACKFILL-RANGE` |
| 401 | No valid credentials (no body) |
| 403 | `CRN-FORBIDDEN`, `CRN-JOB-NOT-EXPOSED`, `CRN-APPROVAL-FORBIDDEN` |
| 404 | `CRN-NOT-FOUND` |
| 409 | `CRN-JOB-STATE`, `CRN-APPROVAL-INVALID` |
| 415 | A change not sent as JSON |
| 422 | Any other Cronlyn error |
| 429 | `CRN-RATE-LIMITED`, with `Retry-After` |

Every refusal is recorded in the audit log, read routes included.

## Audit log and secrets

Every change and every refusal is recorded with the caller's identity (the user name, or `api-key:<name>`), the source `api`, the operation id as the action, the arguments and the result; the operation underneath records its own entry too (`retry`, `pause`...), as for MCP. Secrets are redacted the same way as in the [MCP server](mcp.md#secret-redaction): logs, attempt errors, results, explanations, audit arguments and pause reasons. Payloads are shown only to callers with `jobs:write` ([Payloads](security.md#payloads)).

## Live events

`GET /v1/events` keeps the connection open and streams [server-sent events](https://html.spec.whatwg.org/multipage/server-sent-events.html): one event each time a job changes state, on any node, with its id, name, queue, state and time (never its payload). `?job=`, `?queue=` and `?type=` narrow the stream, and the rules for single jobs filter it per caller. A comment every 15 seconds keeps proxies from closing an idle stream. After a disconnect, the browser's `EventSource` sends `Last-Event-ID` and the stream resumes after that event.

## OpenAPI

`GET /cronlyn/api/v1/openapi.json` is the OpenAPI document of the API, generated by ASP.NET Core: give it to a client generator, Scalar or Swagger UI, or an agent. It needs an authenticated caller, like every route.

## Remote client

An application in [client mode](storage-and-clustering.md#client-mode) can enqueue and manage jobs through the API instead of the database, so it needs no storage credentials at all:

```csharp
builder.Services.AddCronlynClient(cronlyn =>
{
    cronlyn.UseApi(new Uri("https://jobs.example.com/cronlyn/api"), api => api.ApiKey = builder.Configuration["Cronlyn:ApiKey"]);
    cronlyn.AddGeneratePdfJob();
});
```

`IJobScheduler` then works over HTTP: `EnqueueAsync<GeneratePdf>(payload)` serializes the payload with the job's generated JSON metadata and calls `POST /v1/jobs`. The server's errors come back as the same `CronlynException`, with their code and fix. For a bearer token, service discovery or your own handlers, give Cronlyn the `HttpClient` to use:

```csharp
cronlyn.UseApi(new Uri("https+http://jobs/cronlyn/api"), api =>
    api.HttpClient = services => services.GetRequiredService<IHttpClientFactory>().CreateClient("cronlyn"));
```

- The server decides what the client may do: its key needs `jobs:write`, and every job type it enqueues must be exposed on the server (`s.ExposeJobs`).
- `Chain()` and `WaitUntilIdleAsync` are not available over HTTP and throw `NotSupportedException`. Over HTTP, enqueueing cannot join your database transaction.
- A client over HTTP seeds no recurring job: schedules belong to the nodes.
- `UseApi` is for client mode only: in `AddCronlyn`, it stops the app at startup.
