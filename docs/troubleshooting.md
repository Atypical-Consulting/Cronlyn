# Troubleshooting

Find the symptom, then follow its checks in order. Each entry links to the page that explains the behaviour in full. For an exception in your code, its `Code` names the cause: see [Errors](reference.md#errors).

| Symptom | Go to |
| --- | --- |
| A job never runs, or runs late | [A job does not run](#a-job-does-not-run) |
| A recurring job runs at the wrong time | [A recurring job runs at the wrong time](#a-recurring-job-runs-at-the-wrong-time) |
| A job ran twice | [A job ran twice](#a-job-ran-twice) |
| A job stays `Running` | [A job stays Running](#a-job-stays-running) |
| A job is dead-lettered | [A job is dead-lettered](#a-job-is-dead-lettered) |
| The build fails with `CRN0xx` | [The build fails](#the-build-fails) |
| The application stops at startup | [The application does not start](#the-application-does-not-start) |
| The dashboard answers 403 | [The dashboard refuses access](#the-dashboard-refuses-access) |
| An agent or API call is refused | [An agent or API call is refused](#an-agent-or-api-call-is-refused) |
| No alert arrives | [No alert arrives](#no-alert-arrives) |
| A test hangs or fails at random | [A test hangs or is flaky](#a-test-hangs-or-is-flaky) |

## A job does not run

Ask Cronlyn first. `DiagnoseAsync` reads the storage and says what holds the job back, the most blocking reason first:

```csharp
var diagnosis = await jobs.DiagnoseAsync("nightly-report");
foreach (var finding in diagnosis.Findings)
{
    Console.WriteLine($"{finding.Check}: {finding.Message}");
}
```

The dashboard shows the same answer in the **Why it does not run** panel of the job's page, and agents get it from the MCP tool `diagnose_job`. Each check, and what to do about it:

| Finding | Fix |
| --- | --- |
| `Paused`, `QueuePaused` | Read the reason in the finding, then resume the recurring job or the queue; see [Pause, resume, trigger](scheduling.md#pause-resume-trigger) and [Pause a queue](execution.md#pause-a-queue) |
| `NoLiveNode` | Start a node, or give one the [roles](storage-and-clustering.md#node-roles) the job requires and the [queue](storage-and-clustering.md#queues-per-node) it runs in. An app in [client mode](storage-and-clustering.md#client-mode) never runs jobs |
| `Misfired` | No node was up at the occurrence. Choose a [misfire policy](scheduling.md#misfires) that catches up, or [backfill](scheduling.md#backfill-a-past-range) the range |
| `OverlapSkipped` | The previous run was still running; see [Overlapping runs](scheduling.md#overlapping-runs) |
| `CalendarSkipped`, `Postponed` | A [calendar](scheduling.md#holidays-and-calendars) blocks the time |
| `Ended` | The recurring job passed its `EndAt` or its `MaxOccurrences`; see [Start, end and a maximum number of occurrences](scheduling.md#start-end-and-a-maximum-number-of-occurrences) |
| `ConcurrencyLimit`, `RateLimit` | The job waits for its [concurrency](execution.md#concurrency-limits) or [rate limit](execution.md#rate-limits); raise the limit if the backlog grows |
| `LlmRateLimit`, `CostLimit`, `LlmBudget` | See [LLM jobs](llm-jobs.md) |
| `Expired` | The job waited longer than its [time-to-live](execution.md#time-to-live) |
| `NotDueYet` | Nothing is wrong: the finding gives the due time |

No finding means nothing holds the job back. If it still does not start:

- Check that the job is due: a job enqueued by another application starts within a second of its due time, since each node polls the storage every second.
- Check the storage: every node must point to the same database or Redis. SQLite and in-memory storage are single-node; see [Multi-node](storage-and-clustering.md#multi-node).

## A recurring job runs at the wrong time

- **Time zone.** Without a time zone, a schedule runs in UTC. Pass an IANA id: `job.RunOn("0 2 * * *", timeZone: "Europe/Brussels")`. See [Time zones and daylight saving time](scheduling.md#time-zones-and-daylight-saving-time).
- **First occurrence.** A new recurring job's first occurrence is the first one strictly after it is registered: a job registered at 10:00 with `0 10 * * *` first runs the next day.
- **Changed at runtime.** A schedule changed from the dashboard, MCP, the HTTP API or `AddOrUpdateRecurringAsync` is kept across restarts until the declaration in code changes. See [Code, configuration and runtime](scheduling.md#code-configuration-and-runtime).
- **Preview.** `GetNextOccurrencesAsync` and the dashboard list the next occurrences in the schedule's local time, with the calendars applied. Compare them with what you expect before you change anything.

## A job ran twice

Cronlyn's guarantee is **at least once**: a job can run more than once. Each case has its own remedy:

- **A node died or stalled during the run.** A node silent for 60 seconds (`cronlyn.NodeTimeout`) is marked `Dead` and its jobs run again on another node, even if it was only slow. Make the job idempotent; see [Execution and reliability](execution.md).
- **Two nodes share a name.** A node that starts with the `Node.Name` of another releases the jobs left `Running` under that name. Give every running node its own name; see [Multi-node](storage-and-clustering.md#multi-node).
- **The same work was enqueued twice.** Pass an [idempotency key](execution.md#idempotency-keys), so a second enqueue with the same key adds nothing.
- **A recurring occurrence.** Each occurrence creates exactly one execution, whatever the number of nodes. Two executions at the same time usually come from two recurring jobs of the same job: list them with `QueryRecurringJobsAsync(jobName: ...)`.

## A job stays Running

- **The node stopped.** After 60 seconds without a heartbeat the node is marked `Dead` and its jobs are released to another node.
- **The storage was down when the attempt ended.** The node keeps the outcome and retries recording it, after 1, 2, 4, 8 and 16 seconds and then every 30 seconds; the job stays `Running` meanwhile. See [Retries](execution.md#retries).
- **The storage refuses the outcome.** If it answers reads but refuses the run's log lines three times, the outcome is recorded without the lines not stored yet (`ExecutionLogsDropped`); if it refuses the outcome itself three times, without its follow-up jobs (`FollowUpJobsDropped`). Both are logged with the storage's exception.
- **The job itself is stuck.** Set a [timeout](execution.md#timeouts), and pass the `CancellationToken` to every async call (analyzer `CRN020` points at the calls that do not). [Cancel](execution.md#cancellation) it from the dashboard or with `CancelAsync`.

## A job is dead-lettered

A job moves to `DeadLettered` once its retries are spent. Its page keeps every attempt with its exception, its logs and its [run report](jobs.md#run-report).

- Read the last attempt's exception on the dashboard, or ask an agent with [failure diagnosis](mcp.md#failure-diagnosis).
- Fix the cause, then replay it: `RetryAsync(jobId)`, the dashboard's **Retry**, or [`RetryManyAsync`](execution.md#replay-dead-lettered-jobs-in-bulk) for all the jobs of an outage.
- These codes dead-letter a job without the usual retries or after a specific limit:

| Code | Cause |
| --- | --- |
| `CRN-LLM-BUDGET-EXCEEDED` | The execution used its whole [token budget](llm-jobs.md#token-budget-per-execution) |
| `CRN-LLM-INVALID-OUTPUT` | Every [structured-output](llm-jobs.md#invalid-structured-output) attempt was invalid |
| `CRN-LLM-RATE-LIMITED` | The provider throttled the job for more than 1 hour in total |
| `CRN-PAYLOAD-NO-MIGRATION` | A stored payload has no [migration path](jobs.md#payload-versioning) to the current version |
| `CRN-WORKFLOW-VERSION-MISSING` | A workflow run resumed after its version was removed; keep old [versions](workflows.md#change-a-workflows-code-versions) registered until their runs finish |

## The build fails

The analyzers in the `Cronlyn` package check jobs and schedules at compile time:

| Error | Fix |
| --- | --- |
| `CRN001: Duplicate job name` | Give each `[CronlynJob]` its own name |
| `CRN002` | Give the job classes the message names different class names: each gets an `Add<ClassName>Job` method |
| `CRN010: Invalid cron expression` | Fix the field the message names; see [Cron expressions](scheduling.md#cron-expressions) |
| `CRN030` | Make the payload JSON-serializable: no `Stream` or similar property |
| `CRN031` | Pass the payload type the job declares |

See [Analyzers](reference.md#analyzers) for the full list.

## The application does not start

The message names the missing call or the bad value:

| Message | Fix |
| --- | --- |
| `Cronlyn is not registered: call builder.Services.AddCronlyn(...) before app.MapCronlynDashboard().` | Call `AddCronlyn` |
| `The Cronlyn dashboard is not registered: call cronlyn.AddDashboard() in AddCronlyn.` | Add `cronlyn.AddDashboard()`; see [Dashboard](dashboard.md) |
| `The Cronlyn MCP server is not registered: call cronlyn.AddMcp() in AddCronlyn.` | Add `cronlyn.AddMcp()`; see [MCP server](mcp.md) |
| `PipelineJob is not registered. Call cronlyn.AddPipelineJob().` | Register the job class with the method named in the message (the name follows the generator's rule, see [Jobs](jobs.md)) |
| A calendar that was never added | Add the calendar, or fix its name; see [Define a calendar](scheduling.md#define-a-calendar) |
| Two recurring jobs with the same name | Rename one: names are unique across all jobs; see [Recurring jobs and their names](scheduling.md#recurring-jobs-and-their-names) |

After an upgrade, an EF Core app that cannot find a Cronlyn table or column misses a migration: add one and apply it. See [EF Core migrations](storage-and-clustering.md#ef-core-migrations) and [Upgrading](upgrading.md).

## The dashboard refuses access

- **Without `AddSecurity`**, the dashboard answers local requests only; any other request gets HTTP 403. Configure [security](security.md) before you open it beyond the machine.
- **With `AddSecurity`**, a user needs `jobs:read`, and nothing is implicit: a signed-in user who matches no rule can do nothing. Map their role, scope or claim; see [Where permissions come from](security.md#where-permissions-come-from).
- **A page without styles or a script error** means Blazor's assets are not served: host the dashboard in a `Microsoft.NET.Sdk.Web` project; see [Hosting](dashboard.md#hosting).

## An agent or API call is refused

The MCP server and the HTTP API return the same codes, with a message and a suggested fix:

| Code | Fix |
| --- | --- |
| `CRN-FORBIDDEN` | Give the caller the permission the error names, through a role, scope, claim or API key; or relax the [rule](security.md#rules-for-single-jobs) that refuses the job |
| `CRN-JOB-NOT-EXPOSED` | List the job type in `s.ExposeJobs(...)`; see [Exposed job types](mcp.md#exposed-job-types) |
| `CRN-RATE-LIMITED` | The caller passed `MaxChangesPerMinute`; wait for the next minute or raise the cap; see [Cap changes per caller](mcp.md#cap-changes-per-caller) |
| `CRN-APPROVAL-INVALID` | The approval request is not approved, already used, or for other arguments; see [Human approval](mcp.md#human-approval) |
| `CRN-JOB-STATE` | The job's state does not allow the call, for example retrying a running job |
| `CRN-INVALID-REQUEST` | An argument fails validation; the error lists each problem |

## No alert arrives

- Send a test: `await alerts.SendTestAsync("ops")` or the dashboard's **Send test alert**. A refusal throws `CRN-ALERT-FAILED` with the channel and the HTTP status; see [Send a test alert](alerts.md#send-a-test-alert).
- Look for the log events `AlertNotSent`, `AlertDropped` and `AlertCheckFailed`, and the metric `cronlyn.alerts.failed`; see [Delivery](alerts.md#delivery).
- Check that the job is covered: see [Which jobs alert](alerts.md#which-jobs-alert).

## A test hangs or is flaky

- Register a `FakeTimeProvider` and advance it; never wait in real time. See [Testing](testing.md).
- Advance one occurrence at a time and call `WaitUntilIdleAsync()` after each step, so each run finishes before the next is due.
- Executions created at the same instant, which a fake clock makes common, come in job id order: do not assert the order they were enqueued in.
