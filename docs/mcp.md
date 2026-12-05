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

`AddMcp` takes no options: who may do what, which job types agents may schedule, approvals and the change cap are set in [`AddSecurity`](security.md), next to the permissions they limit.

`app.MapCronlynMcp()` without `cronlyn.AddMcp()` stops the app at startup with `The Cronlyn MCP server is not registered: call cronlyn.AddMcp() in AddCronlyn.`

## Authentication

The MCP endpoint always requires an authenticated caller, through your application's default authentication scheme (a JWT bearer scheme, for example) or a Cronlyn [API key](security.md#api-keys) sent as `Authorization: Bearer <key>` or `X-Api-Key: <key>`. A client that connects without valid credentials is refused with HTTP 401. The caller's identity is what the audit log records: the user name, or `api-key:<name>` for a key.

## Tools

| Tool | Permission | Does |
| --- | --- | --- |
| `list_jobs` | `jobs:read` | Lists jobs, newest first (by creation time, then job id), at most 50 per page, with a cursor for the next page; filters on the job name, the state and [tags](jobs.md#tags) (`"tags": { "order": "981" }`, every pair must match), so an agent finds "the job for order 981"; each item has only the job id, name, state and next run time |
| `get_job` | `jobs:read` | One job in full: state, tags, attempts (each with its [run report](jobs.md#run-report): summary and metrics), schedule, result |
| `get_execution_logs` | `jobs:read` | The log lines of a job, oldest first, at most 50 per page, with a cursor for the next page; [secrets redacted](#secret-redaction) |
| `diagnose_job` | `jobs:read` | Why a job (`jobName`) or one execution (`jobId`) has not run or does not run yet: each finding's check and a sentence; see [Why didn't a job run?](execution.md#why-didnt-a-job-run) |
| `explain_failure` | `jobs:read` | A short explanation of why a job failed; see [Failure diagnosis](#failure-diagnosis) |
| `list_approvals` | `jobs:read` | Approval requests, pending ones by default (`state` picks another), newest first, at most 50 per page, with a cursor for the next page; each has a link to its dashboard page; see [Human approval](#human-approval) |
| `schedule_job` | `jobs:write` | Enqueues, delays or schedules an exposed job type, with optional tags (not with a `cron`: a recurring schedule takes no per-job options, `CRN-INVALID-REQUEST`) |
| `retry_job` | `jobs:write` | Runs a dead-lettered, cancelled, expired or skipped job again, with a fresh retry budget; any other state (a succeeded job included) is refused with `CRN-JOB-STATE` |
| `retry_jobs` | `jobs:write` | Runs again the jobs that match a filter (`jobName`, `queue`, `state`, `tags`, `createdAtOrAfter`, `createdBefore`; dead-lettered when `state` is left out), oldest first, at most 50 per call; the response lists the job ids and the cursor of the next call; see [Bulk calls](#bulk-calls) |
| `pause_job` | `jobs:write` | Pauses a recurring job, or resumes it with `resume: true` |
| `pause_queue` | `jobs:write` | Pauses a whole queue, or resumes it with `resume: true`: none of its jobs starts while it is paused; see [Pause a queue](execution.md#pause-a-queue) |
| `backfill_job` | `jobs:write` | Creates one execution per occurrence of a recurring job between `from` and `to` (both included, in the past, at most 1000); occurrences that already have one get none; `dryRun: true` lists the occurrences only; see [Backfill](scheduling.md#backfill-a-past-range) |
| `delete_job` | `jobs:delete` | Deletes a job |

Each tool has a JSON schema for its input and its output. Every tool that changes something accepts `dryRun` and `approvalRequestId`. A call with an argument the tool does not declare is refused with `CRN-INVALID-REQUEST`, naming it: a typo such as `jobNmae` must not widen a filter to every job.

## Permissions

Permissions come from [Security](security.md), the model the dashboard shares:

- Without `cronlyn.AddSecurity`, any authenticated caller has `jobs:read`. Without anything more, an agent can look but not touch.
- With it, a caller has the permissions its roles, scopes, claims or API key are mapped to, and nothing else.
- A call without the permission is refused with code `CRN-FORBIDDEN`, and the error names the permission it needs.
- [Rules for single jobs](security.md#rules-for-single-jobs) apply to every tool: a call on a job a rule refuses is refused with `CRN-FORBIDDEN`, and `list_jobs`, `list_approvals` and `retry_jobs` leave such jobs out.
- Every refusal is recorded in the audit log, read tools included.

## Exposed job types

`schedule_job` only accepts the job types listed with `s.ExposeJobs(...)` in `AddSecurity`. Scheduling any other, for example `charge-order`, is refused with code `CRN-JOB-NOT-EXPOSED`. Agents can still read every job, so they can diagnose any failure.

## Errors

A refused or failed call comes back as a tool result with `isError: true`, carrying the error's [code](reference.md#errors), its message, a suggested fix and the help link: `CRN-FORBIDDEN` for a missing permission or a rule, `CRN-NOT-FOUND` for an unknown job, recurring job or approval, `CRN-JOB-STATE` when the job's state does not allow the call, `CRN-INVALID-REQUEST` for arguments that fail validation.

## Dry runs

Every tool that changes something accepts `dryRun: true`. Nothing changes; the response gives the validation result and what the call would do: for `schedule_job` with a cron schedule the next 5 occurrences, for `retry_jobs` the jobs it would replay.

## Bulk calls

`retry_jobs` replays jobs in bulk, one page per call: at most 50 (or its `limit`, if lower), oldest first. With `dryRun: true` it lists the jobs it would replay and changes nothing. The response's `nextCursor` continues the walk: call again with `cursor` set to it until it is null. The cursor also pins the time of the first call, so a job is changed once even when it still matches afterwards. Each job replayed is recorded in the audit log as a `retry` of that job, with the agent's identity, on top of the call itself. A filter without any criterion is refused with `CRN-INVALID-REQUEST`: changing everything has to be spelled out.

## Cap changes per caller

```csharp
cronlyn.AddSecurity(s => s.MaxChangesPerMinute = 20);
```

An agent in a loop can change many jobs fast. `MaxChangesPerMinute` caps how many changes each caller (its authenticated identity) makes per minute, across all nodes: every call that changes something counts, a dry run does not, nor a call refused for its permission. Minutes are aligned on the UTC clock. A call over the cap changes nothing: it is refused with `CRN-RATE-LIMITED`, whose message says when the next minute starts, and the refusal is recorded in the audit log. A `retry_jobs` call counts one change per job it may replay (its `limit`, 50 by default) and gives back the ones it did not use; with fewer changes left in the minute than its `limit`, it is refused: pass a lower `limit`. Without `MaxChangesPerMinute` (the default), there is no cap.

## Audit log

Every call to a tool that changes something, and every refused call, is recorded with the caller's authenticated identity, the tool, its arguments and its result. The audit log is visible in the dashboard's [audit page](dashboard.md#audit-log).

## Human approval

When the security requires approval for an action such as `CronlynAction.Delete`, an agent's call to `delete_job` does not delete anything. It creates an approval request, shown in the dashboard, and the tool returns the request's id.

```csharp
cronlyn.AddSecurity(s =>
{
    s.RequireApproval(CronlynAction.Delete);
    s.MapScope("cronlyn.admin", CronlynPermissions.JobsRead | CronlynPermissions.JobsDelete); // the agent
    s.MapRole("ops-lead", CronlynPermissions.JobsRead | CronlynPermissions.ApprovalsDecide);  // the approvers
});
```

`RequireApproval` takes the [actions](security.md#permissions) that need a person's approval first: any action that changes something (`Schedule`, `Retry`, `Cancel`, `Trigger`, `Pause`, `Resume`, `ChangeSchedule`, `Delete`). It holds every tool that performs the action, bulk tools included: `CronlynAction.Retry` holds `retry_job` and `retry_jobs`, `CronlynAction.Trigger` holds `backfill_job`. Dashboard users and your own code are never held. The agent still needs the tool's permission: without it the call is refused with `CRN-FORBIDDEN` and no request is created. With it, the result is the usual one with `approvalRequestId` set, and nothing changes. A `dryRun` call creates no request.

A user with `approvals:decide` approves or rejects the request in the dashboard (or in code with `ApprovalService`; see [Wait for human approval](workflows.md#wait-for-human-approval)). Once it is approved, the agent calls the tool again with the same arguments and `approvalRequestId`. The request stores the arguments of the call that created it, and the second call goes ahead only if:

- the request is approved and came from MCP,
- it is for the same tool, with exactly the same arguments (argument names are compared case-insensitively, in any order; `approvalRequestId` and `dryRun` are left out), so an approval to pause `nightly-report` cannot resume it or pause another job,
- it was created by the same caller (the same agent identity or `api-key:<name>`),
- it was not used yet: an approval is good for one call.

Any other call with that `approvalRequestId` is refused with `CRN-APPROVAL-INVALID` and changes nothing, even a call whose action is not held, such as a resume with the approval of a pause. A call that names an argument twice in different cases (`jobId` and `JobId`) is refused the same way.

The agent never approves its own request, even when its identity has `approvals:decide`: see [Four-eyes approvals](security.md#four-eyes-approvals). The agent can follow its requests with `list_approvals`. Both calls are in the audit log.

## Failure diagnosis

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
