# MCP server

`Cronlyn.Mcp` exposes the scheduler as an MCP (Model Context Protocol) server. An agent (Claude, Copilot, your own) can check job status, diagnose a failure or schedule a task, within limits the operator sets. Every action that changes something needs a permission, can be simulated first, and is audited.

```bash
dotnet add package Cronlyn.Mcp
```

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddMcp();
    cronlyn.AddSecurity(s =>
    {
        s.MapScope("cronlyn.write", CronlynPermissions.JobsRead | CronlynPermissions.JobsWrite);
        s.MapRole("ops-admin", CronlynPermissions.All);
        s.AddApiKeys(builder.Configuration.GetSection("Cronlyn:ApiKeys"));
        s.ExposeJobs("send-reminder", "generate-report");
    });
});

var app = builder.Build();
app.MapCronlynMcp(); // MapCronlynMcp(string path = "/cronlyn/mcp")
```

`AddMcp` takes no options: who may do what, which job types agents may schedule, approvals and the change cap are set in [`AddSecurity`](security.md), so they hold for the [HTTP API](api.md) as well. An agent cannot get around a rule by calling the other endpoint with the same key.

`app.MapCronlynMcp()` without `cronlyn.AddMcp()` stops the app at startup with `The Cronlyn MCP server is not registered: call cronlyn.AddMcp() in AddCronlyn.`

## Authentication

The MCP endpoint always requires an authenticated caller, through your application's default authentication scheme (a JWT bearer scheme, for example) or a Cronlyn [API key](security.md#api-keys) sent as `Authorization: Bearer <key>` or `X-Api-Key: <key>`. A client that connects without valid credentials is refused with HTTP 401. The caller's identity is what the audit log records: the user name, or `api-key:<name>` for a key.

## Tools

| Tool | Permission | Does |
| --- | --- | --- |
| `list_jobs` | `jobs:read` | Lists jobs, newest first (by creation time, then job id), at most 50 per page, with a cursor for the next page. Filters, with the names of `JobFilter`: `jobName`, `state`, `queue`, `nodeId`, `recurringJobName`, [tags](jobs.md#tags) (`"tags": { "order": "981" }`, every pair must match, so an agent finds "the job for order 981"), and a creation time range (`createdAtOrAfter` included, `createdBefore` excluded), so it also answers "what ran last night". Each item has only the job id, name, state and the time of its state: the next run when waiting, the start time and node when running, the finish time when finished. `list_jobs` with `state: Running` lists what runs now, and where |
| `get_job` | `jobs:read` | One job in full: state, tags, attempts (each with its [run report](jobs.md#run-report): summary and metrics), result, and for an occurrence of a recurring job its name, `schedule` and paused state. With `waitSeconds` (at most 60), it answers once the job has finished, or when the wait is over, with the job as it is then; see [Wait for a job](#wait-for-a-job) |
| `get_execution_logs` | `jobs:read` | The log lines of a job, oldest first, at most 50 per page, with a cursor for the next page; [secrets redacted](#secret-redaction) |
| `diagnose_job` | `jobs:read` | Why a job (`jobName`) or one execution (`jobId`) has not run or does not run yet: each finding's check and a sentence (a pause's reason included); see [Why didn't a job run?](execution.md#why-didnt-a-job-run) |
| `explain_failure` | `jobs:read` | A short explanation of why a job failed; see [Failure diagnosis](#failure-diagnosis) |
| `list_job_types` | `jobs:read` | The job types this app registers: name, queue, whether agents may schedule it ([exposed](#exposed-job-types)), its own [retention](storage-and-clustering.md#retention), the JSON schema of its payload (so an agent builds a valid `schedule_job` call the first time), and its recurring jobs, each with its name, `schedule`, next run, last occurrence and pause (by whom, since when, why) |
| `list_recurring_jobs` | `jobs:read` | The recurring jobs (`jobName` keeps one job type's), ordered by name, at most 50 per page, with a cursor for the next page: each with its job type, `schedule`, payload, source (`Code`, `Configuration` or `Runtime`), next due time (null once it has ended), last occurrence and pause (by whom, since when, why) |
| `list_queues` | `jobs:read` | The queues, highest priority first: how many jobs wait in each, and whether it is paused, by whom and why |
| `list_nodes` | `jobs:read` | The nodes: status, roles, the queues each claims, start time, last heartbeat and how many jobs each runs |
| `get_health` | `jobs:read` | What needs attention, most serious first, and an overall status; see [Health](#health) |
| `list_approvals` | `jobs:read` | Approval requests, pending ones by default (`state` picks another), newest first, at most 50 per page, with a cursor for the next page; each has a link to its dashboard page; see [Human approval](#human-approval) |
| `schedule_job` | `jobs:write` | Enqueues or delays an exposed job type, with optional tags, or adds or updates one of its recurring jobs (no tags with a `schedule`: a recurring schedule takes no per-job options, `CRN-INVALID-REQUEST`); see [Schedule a job](#schedule-a-job) |
| `update_job` | `jobs:write` | Moves a job that has not started (`runAt`) and/or replaces its payload; a new payload only for an [exposed](#exposed-job-types) job type (`CRN-JOB-NOT-EXPOSED`), a job that has started is refused with `CRN-JOB-STATE`; see [Change a pending job](execution.md#change-a-pending-job) |
| `trigger_job` | `jobs:write` | Runs a recurring job now and returns the new execution's id; the next scheduled run does not move |
| `retry_job` | `jobs:write` | Runs a dead-lettered, cancelled, expired or skipped job again, with a fresh retry budget; any other state (a succeeded job included) is refused with `CRN-JOB-STATE` |
| `retry_jobs` | `jobs:write` | Runs again the jobs that match a filter (the names of `list_jobs`, `tags` included; dead-lettered when `state` is left out), oldest first, at most 50 per call; the response lists the job ids and the cursor of the next call; see [Bulk calls](#bulk-calls) |
| `cancel_job` | `jobs:write` | Cancels a job; the result says `Cancelled` (it had not started), `Requested` (it is running: its token is signalled within a second), `AlreadyFinished` or `NotFound` |
| `cancel_jobs` | `jobs:write` | Cancels the waiting and running jobs that match a filter (the names of `list_jobs`, `tags` included), at most 50 per call; see [Bulk calls](#bulk-calls) |
| `pause_job` | `jobs:write` | Pauses a recurring job, with an optional `reason`, or resumes it with `resume: true` |
| `pause_queue` | `jobs:write` | Pauses a whole queue, with an optional `reason`, or resumes it with `resume: true`: none of its jobs starts while it is paused; see [Pause a queue](execution.md#pause-a-queue) |
| `backfill_job` | `jobs:write` | Creates one execution per occurrence of a recurring job between `from` and `to` (both included, in the past, at most 1000); occurrences that already have one get none; `dryRun: true` lists the occurrences only; see [Backfill](scheduling.md#backfill-a-past-range) |
| `remove_recurring_job` | `jobs:write` | Removes a recurring job added at runtime (the action `Unschedule`); its executions stay. One declared in code or configuration is refused with `CRN-RECURRING-DECLARED`: pause it instead; see [Code, configuration and runtime](scheduling.md#code-configuration-and-runtime) |
| `delete_job` | `jobs:delete` | Deletes a job |

Each tool has a JSON schema for its input and its output. Every tool that changes something accepts `dryRun` and `approvalRequestId`. A call with an argument the tool does not declare is refused with `CRN-INVALID-REQUEST`, naming it: a typo such as `jobNmae` must not widen a filter to every job. Names are compared by exact case, as the tools bind them, so `DryRun`, `Resume` or a second `QUEUE` is refused the same way rather than read by the security checks and ignored by the tool.

Fewer tools that do more is a choice: an agent picks a tool from its description, and two tools that overlap make it pick the wrong one. There is no separate tool for running jobs (`list_jobs` with `state: Running`), for history (`list_jobs` with a time range), for recurring schedules (`list_job_types`) or for "trigger and wait" (`trigger_job`, then `get_job` with `waitSeconds`). Deleting many jobs and reading the audit log are left to people, in the dashboard and the [HTTP API](api.md).

## Wait for a job

`get_job` with `waitSeconds` lets an agent start something and learn how it ended without polling: `trigger_job` for `nightly-report`, then `get_job` for the returned id with `waitSeconds: 60`. The call answers as soon as the job is finished (`Succeeded`, `Skipped`, `Expired`, `Cancelled` or `DeadLettered`; a job waiting for a retry is not finished), or after the wait, with the job in its current state. A wait that ends early is not an error: the agent reads `state` and waits again if it needs to.

## Health

`get_health` answers "is everything all right?" in one call, from what storage holds. Its status is `Healthy`, `Degraded` or `Unhealthy`, and each item has a kind, a target, a sentence, a count and a time:

| Kind | Found when | Status |
| --- | --- | --- |
| `Failing`, `Slow`, `MissedDeadline`, `NoRecentSuccess` | A job's alert rules are broken: it fails, runs too long, missed its deadline, or has not succeeded within its `RequireSuccessWithin` window ([health checks](observability.md#health-checks)); the same items send [alerts](alerts.md); one per job, one per execution for `Slow` | Unhealthy |
| `NoLiveNode` | No node is alive, or none has the roles or claims the queue a waiting job needs | Unhealthy |
| `DeadLettered` | A job name has dead-lettered jobs: how many, and the latest | Degraded |
| `Paused` | A recurring job is paused: by whom, since when and why | Degraded |
| `QueuePaused` | A queue is paused: by whom, since when and why | Degraded |
| `NodeDead` | A node was marked dead in the last 24 hours | Degraded |

Items come most serious first. The same answer is on the dashboard's Overview and at `GET /cronlyn/api/v1/health`; in code, `IJobScheduler.GetHealthAsync()`.

## Permissions

Permissions come from [Security](security.md), the model the dashboard shares:

- Without `cronlyn.AddSecurity`, any authenticated caller has `jobs:read`. Without anything more, an agent can look but not touch.
- With it, a caller has the permissions its roles, scopes, claims or API key are mapped to, and nothing else.
- A call without the permission is refused with code `CRN-FORBIDDEN`, and the error names the permission it needs.
- [Rules for single jobs](security.md#rules-for-single-jobs) apply to every tool: a call on a job a rule refuses is refused with `CRN-FORBIDDEN`, and the list and bulk tools (`list_jobs`, `list_job_types`, `list_approvals`, `retry_jobs`, `cancel_jobs`) leave such jobs out.
- Every refusal is recorded in the audit log, read tools included.

## Exposed job types

`schedule_job` only accepts the job types listed with `s.ExposeJobs(...)` in `AddSecurity`, the same list the [HTTP API](api.md) uses. Scheduling any other, for example `charge-order`, is refused with code `CRN-JOB-NOT-EXPOSED`, and so is giving a new payload to one with `update_job` (a result delivery's `<job>:send` included); `update_job` with `runAt` alone moves a job of any type. Agents can still read every job, so they can diagnose any failure.

## Schedule a job

`schedule_job` takes the job type (`jobName`), its `payload`, and one of:

- nothing: the job is enqueued now;
- `runAt` or `delaySeconds`: it runs once, later;
- `schedule`: a recurring schedule, the JSON form of [`RecurringSchedule`](scheduling.md#the-recurringschedule-record) (`cron` or `interval`, `afterCompletion`, `timeZone`, `startAt`, `endAt`, `maxOccurrences`, `skipOn`, `postponeOn`), for the recurring job `recurringJobName` (the job name when omitted). An unknown member is refused.

```json
{ "jobName": "send-reminder", "recurringJobName": "reminder-42", "payload": { "userId": 42 }, "schedule": { "interval": "00:45:00", "skipOn": "be-holidays" } }
```

A recurring call adds or updates the recurring job as [`AddOrUpdateRecurringAsync`](scheduling.md#add-or-update) does, and the response says `created`, `updated` or `unchanged`. Creating a recurring job is the [action](security.md#permissions) `Schedule`, changing an existing one is `ChangeSchedule` (an unchanged call included): both need `jobs:write`, and [`RequireApproval`](#human-approval) can hold either. A one-off call accepts `skipOn` and `postponeOn` [calendars](scheduling.md#calendars-for-one-off-jobs) at the top level. A name held by another job type is refused with `CRN-RECURRING-CONFLICT`, an invalid name or schedule with `CRN-SCHED-INVALID`. A [rule](security.md#rules-for-single-jobs) sees the recurring job name in `JobTarget.RecurringJobName`.

## Errors

A refused or failed call comes back as a tool result with `isError: true`, carrying the error's [code](reference.md#errors), its message, a suggested fix and the help link: `CRN-FORBIDDEN` for a missing permission or a rule, `CRN-NOT-FOUND` for an unknown job, recurring job or approval, `CRN-JOB-STATE` when the job's state does not allow the call, `CRN-INVALID-REQUEST` for arguments that fail validation. The [HTTP API](api.md#errors) returns the same codes.

## Dry runs

Every tool that changes something accepts `dryRun: true`. Nothing changes; the response gives the validation result and what the call would do: for `schedule_job` with a schedule the next 5 occurrences, with its calendars applied (a skipped occurrence is left out, a postponed one appears at its new time), for `update_job` the new due time, for the bulk tools the jobs they would change.

## Bulk calls

`retry_jobs` and `cancel_jobs` change jobs in bulk, one page per call: at most 50 (or their `limit`, if lower), oldest first. With `dryRun: true` they list the jobs they would change and change nothing. The response's `nextCursor` continues the walk: call again with `cursor` set to it until it is null. The cursor also pins the time of the first call, so a job is changed once even when it still matches afterwards. Each job changed is recorded in the audit log as a `retry` or `cancel` of that job, with the agent's identity, on top of the call itself. A filter without any criterion is refused with `CRN-INVALID-REQUEST`: changing everything has to be spelled out.

## Cap changes per caller

```csharp
cronlyn.AddSecurity(s => s.MaxChangesPerMinute = 20);
```

An agent in a loop can change many jobs fast. `MaxChangesPerMinute` caps how many changes each caller (its authenticated identity) makes per minute, across all nodes and across the MCP server and the [HTTP API](api.md) together: every call that changes something counts, a dry run does not, nor a call refused for its permission. Minutes are aligned on the UTC clock. A call over the cap changes nothing: it is refused with `CRN-RATE-LIMITED`, whose message says when the next minute starts, and the refusal is recorded in the audit log. A `retry_jobs` or `cancel_jobs` call counts one change per job it may change (its `limit`, 50 by default) and gives back the ones it did not use; with fewer changes left in the minute than its `limit`, it is refused: pass a lower `limit`. Without `MaxChangesPerMinute` (the default), there is no cap.

## Audit log

Every call to a tool that changes something, and every refused call, is recorded with the caller's authenticated identity, the tool, its arguments and its result. The audit log is visible in the dashboard's [audit page](dashboard.md#audit-log).

## Human approval

When the security requires approval for an action such as `CronlynAction.Delete`, an agent's call to `delete_job` does not delete anything. It creates an approval request, shown in the dashboard, and the tool returns the request's id.

[![An approval request in the dashboard, opened as the demo approver: what is asked, a comment field, and the Approve and Reject buttons.](images/dashboard-approval.webp)](images/dashboard-approval.webp)

```csharp
cronlyn.AddSecurity(s =>
{
    s.RequireApproval(CronlynAction.Delete);
    s.MapScope("cronlyn.admin", CronlynPermissions.JobsRead | CronlynPermissions.JobsDelete); // the agent
    s.MapRole("ops-lead", CronlynPermissions.JobsRead | CronlynPermissions.ApprovalsDecide);  // the approvers
});
```

`RequireApproval` takes the [actions](security.md#permissions) that need a person's approval first: any action that changes something (`Schedule`, `Update`, `Retry`, `Cancel`, `Trigger`, `Pause`, `Resume`, `ChangeSchedule`, `Unschedule`, `Delete`). It holds every tool that performs the action, bulk tools included: `CronlynAction.Retry` holds `retry_job` and `retry_jobs`, `CronlynAction.Trigger` holds `trigger_job` and `backfill_job`. It holds the same calls made through the [HTTP API](api.md#changes-dry-runs-and-approvals). Dashboard users and your own code are never held. The agent still needs the tool's permission: without it the call is refused with `CRN-FORBIDDEN` and no request is created. With it, the result is the usual one with `approvalRequestId` set, and nothing changes. A `dryRun` call creates no request.

A user with `approvals:decide` approves or rejects the request in the dashboard (or in code with `ApprovalService`; see [Wait for human approval](workflows.md#wait-for-human-approval)). Once it is approved, the agent calls the tool again with the same arguments and `approvalRequestId`. The request stores the arguments of the call that created it, and the second call goes ahead only if:

- the request is approved and came from MCP (an approval asked through the HTTP API is redeemed through the HTTP API),
- it is for the same tool, with exactly the same arguments (in any order; `approvalRequestId` and `dryRun` are left out), so an approval to pause `nightly-report` cannot resume it or pause another job,
- it was created by the same caller (the same agent identity or `api-key:<name>`),
- it was not used yet: an approval is good for one call.

Any other call with that `approvalRequestId` is refused with `CRN-APPROVAL-INVALID` and changes nothing, even a call whose action is not held, such as a resume with the approval of a pause.

The agent never approves its own request, even when its identity has `approvals:decide`: see [Four-eyes approvals](security.md#four-eyes-approvals). The agent can follow its requests with `list_approvals`. Both calls are in the audit log.

## Failure diagnosis

[![The execution sheet of a dead-lettered execution after Explain: the summary, the probable cause and the suggested fixes written from the attempts and the redacted logs.](images/dashboard-explain.webp)](images/dashboard-explain.webp)

`explain_failure`, the dashboard's Explain button, and `IFailureExplainer` in code all return:

- a summary,
- the probable cause,
- suggested fixes,
- the attempts and log lines the explanation is based on.

Without an LLM, the explanation is built from rules: error grouping, first and last failure, retry history. With `Cronlyn.AI` and a `default` [model alias](llm-jobs.md#register-models), an LLM writes the explanation from those same facts, for example why `sync-invoices` failed 5 times with a `SqlException` timeout. The response has the same shape either way.

## Secret redaction

Secrets are removed whenever logs leave Cronlyn for an LLM, an agent or a person: in `get_execution_logs` results, in `get_job`'s payload (hidden entirely from callers without `jobs:write`, see [Payloads](security.md#payloads)), result and attempt errors, in `explain_failure`'s attempts and log lines and the facts sent to the model for a diagnosis, and in the dashboard's logs, attempt errors and audit page. A password in a connection string, for example, is replaced by `[REDACTED]`.

Cronlyn knows the common patterns: passwords, secrets, keys and tokens as `key=value`, `key: value` or JSON (`"password": "..."`, `AccountKey=`, `aws_secret_access_key`, `sig=`), bearer tokens and `Authorization: Basic`, passwords in URLs (`postgres://user:...@host`), JWTs, Cronlyn API keys (`crn_...`) and provider key formats (`sk-...`, AWS, GitHub, Slack, Google). Add your own:

```csharp
cronlyn.Redaction.Add(new Regex(@"iban=\w+"));
```
