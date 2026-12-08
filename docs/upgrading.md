# Upgrading

Each release with breaking changes gets a section here: what to do before the upgrade, then every change that stops your code compiling or changes what it does. Read the sections from your current version up. [Changelog](../CHANGELOG.md) lists every change, breaking or not.

## From 0.3 to 0.4

### Registration methods of classes ending in `Job`

The generator no longer doubles the suffix: a job class `PipelineJob` registers with `AddPipelineJob`, where 0.3 generated `AddPipelineJobJob`. Classes whose name does not end in `Job` are unchanged, and so is a class named exactly `Job` (`AddJobJob`). See [Registration](jobs.md#registration).

1. Call the new name. 0.4 still generates `AddPipelineJobJob` as an `[Obsolete]` forwarder, hidden from IntelliSense, so existing code builds and gets a warning (CS0618) naming the new method; with `TreatWarningsAsErrors` it fails until you rename the call.
2. The forwarders are removed in a later version.
3. `Pipeline` and `PipelineJob` in one project now generate the same method, so they fail the build with `CRN002`: give them different class names.

## From 0.2 to 0.3

### Before you deploy 0.3

1. Coming from 0.1? Go through 0.2 first: 0.3 no longer reads what 0.1 stored. Deploy 0.2 as [From 0.1 to 0.2](#from-01-to-02) describes and start a 0.2 node once on the storage. That start converts every recurring job 0.1 stored, except one created at runtime and left paused: resume it on 0.2 (or remove it and add it again) before you move on. On EF Core, `SELECT Name FROM recurring_jobs WHERE Schedule IS NULL` (in the `cronlyn` schema, or `cronlyn_recurring_jobs` on SQLite and MySQL) must return no row; on Redis, every `{cronlyn}:rec:*` hash must have a `sched` field. On Redis, that start also indexes the waiting jobs 0.1 wrote, which 0.3 no longer does.
2. EF Core: add a migration (`dotnet ef migrations add CronlynV03`) and apply it. It adds three indexes, on `jobs (FinishedAt)`, `attempts (StartedAt)` and `attempts (FinishedAt)`, which the API's [event stream](api.md#event-stream) reads every second, and drops the 0.1 columns `Cron`, `TimeZone`, `CodeCron` and `CodeTimeZone` of `recurring_jobs`, which 0.2 emptied as it converted each recurring job; see [EF Core migrations](storage-and-clustering.md#ef-core-migrations). It changes no other column. Without the indexes the stream still works, but each read scans the tables. The stream reads the changes 0.2 wrote too, from the same tables: a stream resumed from a cursor older than the upgrade gets them.
3. Redis has no schema: there is nothing to run. 0.3 indexes each job change it writes in `{cronlyn}:changes` for the event stream; the changes written before the upgrade are not in it, so a stream resumed from a cursor older than the upgrade does not get them.
4. The [throughput](observability.md#throughput) series (`GetThroughputAsync`, the dashboard's overview chart) is new in 0.3. 0.2 counted nothing, so the series starts at 0 when the first 0.3 node starts, whatever ran before.
5. Nothing in 0.3 promises that 0.2 and 0.3 nodes can share a storage: a 0.2 node writes neither the throughput counts nor, on Redis, the event stream's index. Stop every 0.2 node, apply the migration, then start the 0.3 nodes. The jobs a node was running when it stopped are released as usual: those of a node that stopped gracefully at once, those of a node that crashed once the 0.3 nodes see it dead.

## From 0.1 to 0.2

Version 0.2.0 reshapes the public API before it settles: recurring jobs, registration, bulk calls and error codes change. Most changes fail the build with a clear error. The ones the compiler cannot catch are marked **Runtime**.

### Before you deploy

1. Update every Cronlyn package to the same version. They are released together, and `Cronlyn.Mcp` now references `Cronlyn.Api`.
2. EF Core: add a migration (`dotnet ef migrations add CronlynV02`) and apply it before the first 0.2 node starts. It adds the `job_tags` table and the columns for several recurring jobs per job, overlap policies and pause reasons; see [EF Core migrations](storage-and-clustering.md#ef-core-migrations). Nothing is converted by the migration: a recurring job written by 0.1 is read from its old columns, and its first write stores the new form. 0.3 drops those columns: start a 0.2 node once before you move to 0.3 (see [From 0.2 to 0.3](#from-02-to-03)).
3. Redis has no schema: there is nothing to run.
4. Nothing in 0.2 promises that 0.1 and 0.2 nodes can share a storage. Stop every 0.1 node, apply the migration, then start the 0.2 nodes.

### Registration

| 0.1 | 0.2 |
| --- | --- |
| `builder.Services.AddCronlynDashboard()` | `cronlyn.AddDashboard()` inside `AddCronlyn` |
| `cronlyn.Security(s => ...)` | `cronlyn.AddSecurity(s => ...)` |
| `cronlyn.AddMcp(mcp => mcp.ExposeJobs(...))` | `cronlyn.AddMcp()` and `s.ExposeJobs(...)` in `AddSecurity` |
| `mcp.MaxChangesPerMinute = 20` | `s.MaxChangesPerMinute = 20` in `AddSecurity` |
| `mcp.RequireApproval(McpToolNames.DeleteJob)` | `s.RequireApproval(CronlynAction.Delete)`: by action, so every tool and HTTP route that deletes is held |
| `Cronlyn.Mcp.CronlynApiKeys` | `Cronlyn.Api.CronlynApiKeys`; `s.AddApiKeys(...)` is unchanged |
| `app.MapCronlynMcp(pattern: "/agents")` | `app.MapCronlynMcp(path: "/agents")` |

Before and after, for an app with the dashboard and the MCP server:

<!-- snippet: skip the 0.1 API, removed in 0.2 -->
```csharp
// 0.1
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddMcp(mcp => mcp.ExposeJobs("send-reminder").RequireApproval(McpToolNames.DeleteJob));
    cronlyn.Security(s => s.MapRole("ops-admin", CronlynPermissions.All));
});
builder.Services.AddCronlynDashboard();
```

```csharp
// 0.2
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddDashboard();
    cronlyn.AddMcp();
    cronlyn.AddSecurity(s =>
    {
        s.MapRole("ops-admin", CronlynPermissions.All);
        s.ExposeJobs("send-reminder");
        s.RequireApproval(CronlynAction.Delete);
    });
});
```

`ExposeJobs`, `MaxChangesPerMinute` and `RequireApproval` now hold for the [HTTP API](api.md) as well as for the MCP server. `app.MapCronlynDashboard()` without `cronlyn.AddDashboard()` stops the app at startup with a message that names the missing call.

### Recurring jobs

A job can now have several recurring jobs, each with its own name, payload and [`RecurringSchedule`](scheduling.md#the-recurringschedule-record); see [Recurring jobs and their names](scheduling.md#recurring-jobs-and-their-names). Schedules declared with `job.RunOn(...)` keep working unchanged.

| 0.1 | 0.2 |
| --- | --- |
| `ScheduleRecurringAsync(jobName, cron, timeZone, payload)` | `AddOrUpdateRecurringAsync(recurringJobName, jobName, schedule, payload)`, or `AddOrUpdateRecurringAsync<TJob>(recurringJobName, schedule, payload)` |
| `UpdateRecurringAsync(name, cron: ..., timeZone: ...)` | `AddOrUpdateRecurringAsync` with the whole schedule |
| `RecurringJob.Cron`, `RecurringJob.TimeZone` | `RecurringJob.Schedule.Cron`, `RecurringJob.Schedule.TimeZone`; `Cron` is null for an [interval](scheduling.md#fixed-intervals) |
| Parameter `name` of `PauseRecurringAsync`, `ResumeRecurringAsync`, `TriggerRecurringAsync`, `BackfillAsync` | `recurringJobName`: only calls with a named argument change |
| `DiagnosisCheck.Holiday` | `DiagnosisCheck.CalendarSkipped` |

<!-- snippet: skip the 0.1 API, removed in 0.2 -->
```csharp
// 0.1
await jobs.UpdateRecurringAsync("nightly-report", cron: "0 3 * * *");
```

```csharp
// 0.2
await jobs.AddOrUpdateRecurringAsync<NightlyReport>("nightly-report",
    new RecurringSchedule { Cron = "0 3 * * *", TimeZone = "Europe/Brussels" });
```

- **Runtime.** `AddOrUpdateRecurringAsync` replaces every field of the schedule. `UpdateRecurringAsync` kept the cron or time zone you left null; a null `TimeZone` now means UTC. Pass the time zone each time.
- An unknown recurring job name throws `CronlynException` with `CRN-NOT-FOUND`, not `InvalidOperationException`.
- **Runtime.** At startup, a node no longer removes the recurring jobs created at runtime. One whose job class is gone stays listed and never runs: remove it with `RemoveRecurringAsync`. See [Code, configuration and runtime](scheduling.md#code-configuration-and-runtime).
- **Runtime.** A schedule changed at runtime under 0.1 is kept at the upgrade, as long as its declaration in code has not changed since.
- `DiagnosisCheck` values are renumbered. Compare them by name; never store their numbers.

### Querying and changing jobs

| 0.1 | 0.2 |
| --- | --- |
| `GetExecutionsAsync("heartbeat")` | `QueryJobsAsync(new JobFilter { JobName = "heartbeat" })`, which returns a `Page<JobExecution>` |
| `RetryManyAsync(new RetryFilter { ... })` | `RetryManyAsync(new JobFilter { ... })`: the same properties, plus `State`, `NodeId`, `RecurringJobName` and `Tags` |
| `await CancelAsync(jobId)` | Returns a `CancelResult`: `Cancelled`, `Requested`, `AlreadyFinished` or `NotFound` |
| `await RetryAsync(jobId)` | Returns `false` when the job's state does not allow a retry or the id is unknown |
| `DiagnoseAsync(jobId)` | Returns `null` for an unknown id |
| `PauseQueueAsync(queue, token)`, `PauseRecurringAsync(name, token)` | A `reason` comes before the token: pass the token by name, `cancellationToken: token` |

- **Runtime.** `GetExecutionsAsync` returned the executions oldest first. `QueryJobsAsync` pages them newest first, 50 per page by default (`limit` up to 500); follow `NextCursor` for more. A test that read the first item now reads the latest. See [Change many jobs at once](execution.md#change-many-jobs-at-once).
- **Runtime.** `Debounce = true` without an `IdempotencyKey` was ignored. It is now refused with `CRN-INVALID-REQUEST`; see [Debounce](execution.md#debounce).
- Bulk calls (`RetryManyAsync`, `CancelManyAsync`, `DeleteManyAsync`) refuse a filter without any criterion.

### Errors

- **Runtime.** An invalid input throws `CronlynException` with a code from `CronlynErrorCodes`, instead of `ArgumentException` or `InvalidOperationException`. Catch `CronlynException` and test its `Code`. A null or empty argument still throws `ArgumentException`. See [Errors](reference.md#errors).
- **Runtime.** The MCP error codes lose their `MCP` part, because the HTTP API returns them too: `CRN-MCP-FORBIDDEN` becomes `CRN-FORBIDDEN`, and likewise `CRN-RATE-LIMITED`, `CRN-APPROVAL-INVALID` and `CRN-JOB-NOT-EXPOSED`. Update any agent prompt, client or alert that matches the old codes.

### MCP clients

- `schedule_job` takes a `schedule` object (the JSON form of `RecurringSchedule`) and a `recurringJobName`, instead of `cron` and `timeZone`. See [Schedule a job](mcp.md#schedule-a-job).
- `get_job` returns the `schedule` of a recurring occurrence.
- New tools: `list_recurring_jobs` and `remove_recurring_job`.
- Every tool that changes something can now be held for [human approval](mcp.md#human-approval).

### No longer public

- The storage layer (`IJobStorage` and its records) is internal. The EF Core, Redis and in-memory providers are the only storages; an application reads jobs through `IJobScheduler`. See [Storage and clustering](storage-and-clustering.md).
- The job registry and the DI plumbing are internal.
- The dashboard's Blazor components moved to `Cronlyn.Dashboard.Internal` and are not a supported API.
- `WorkflowDefinition.Version` is removed. Give the version to `AddWorkflow(..., version: 2)`; a run records it in `WorkflowInstance.Version`. See [Change a workflow's code](workflows.md#change-a-workflows-code-versions).
- The fluent job options (`job.RateLimit(...)`, `job.SkipOn(...)`, `job.RequireSuccessWithin(...)` and the others) are generic extension methods. Your code compiles unchanged, but a library compiled against 0.1 must be rebuilt.

## From the previews before 0.1

The previews configured the dashboard, the MCP server and approvals separately. Those settings are gone:

| Before | Now |
| --- | --- |
| `app.MapCronlynDashboard(d => d.AdminPolicy = "CronlynAdmin")` | `s.MapRole("<admin role>", CronlynPermissions.All)` |
| `d.ViewerPolicy = "CronlynViewer"` | `s.MapRole("<viewer role>", CronlynPermissions.JobsRead \| CronlynPermissions.AuditRead)` |
| `mcp.GrantWrite(policy: ...)`, `mcp.GrantDelete(policy: ...)` | `MapRole`, `MapScope`, `MapClaim` or an API key with `jobs:write`, `jobs:delete` |
| `McpPermissions.Read`, `Write`, `Delete` | `CronlynPermissions.JobsRead`, `JobsWrite`, `JobsDelete` |
| `mcp.ApproverRole`, `WaitForApprovalAsync(..., approverRole: ...)`, `ApprovalRequest.ApproverRole` | `approvals:decide`, plus an `Authorize` rule on `CronlynAction.Approve` and `Reject` for per-workflow approvers |

A policy that only required a role maps one to one. A policy with other requirements becomes a claim (`MapClaim`) or an `Authorize` rule; see [Security](security.md).
