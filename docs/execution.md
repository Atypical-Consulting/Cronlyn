# Execution and reliability

Cronlyn's delivery guarantee is **at least once**: a job can run more than once, for example when a node dies in the middle of a run and the job is picked up again. [Idempotency keys](#idempotency-keys) prevent the same job from being enqueued twice, not from running twice: for an "exactly once" effect, make the job itself idempotent, for example by using `JobContext.JobId` as a deduplication key in your own writes. A failing job is retried by an explicit policy, then set aside in the dead letter state.

## Job states

| State | Meaning |
| --- | --- |
| `Scheduled` | Waiting for its time, or for its next retry |
| `Enqueued` | Due, waiting for a worker |
| `Running` | Running on a node |
| `Succeeded` | Finished without error |
| `Skipped` | Not run: an overlapping cron occurrence, a holiday, an occurrence an [enqueue filter](#enqueue-filters) refused, or a [middleware](#middleware) decided to skip it |
| `Expired` | Not run: it waited longer than its [time-to-live](#time-to-live) |
| `Cancelled` | Stopped on request |
| `DeadLettered` | Failed for good; can be replayed by hand |

Each attempt is recorded with its outcome and exception. `TimedOut` is the outcome of an attempt, not a job state.

[![A new job is Scheduled when due later, Enqueued when due now, or Skipped when its occurrence is refused. Scheduled becomes Enqueued at its due time. A node claims an Enqueued job, which becomes Running. Running ends Succeeded, goes back to Scheduled when the attempt fails with retries left, becomes DeadLettered when none are left, returns to Enqueued when its node dies, or ends Cancelled or Skipped. A waiting job can be Cancelled or Expired. A replay sends a DeadLettered job back to Enqueued.](images/job-states.svg)](images/job-states.svg)

If the storage is down when an attempt ends, the node keeps the outcome and tries again to record it, after 1, 2, 4, 8 and 16 seconds and then every 30 seconds, until the storage answers; the job stays `Running` meanwhile. The outcome is recorded once the storage is back, unless the node was declared dead in the meantime and the job released, in which case it is discarded (the job runs again elsewhere). The same goes for the read of past attempts that decides whether a failed attempt is retried. The run's log lines are written first, and lines the storage refused are kept and sent with the next write. The retries themselves (`OutcomeNotRecorded`) go to your logging providers only, not to the run's own log. A storage that answers reads but refuses the same write three times refuses what that write holds: refused log lines leave the outcome recorded without the lines not stored yet (the `ExecutionLogsDropped` error); a refused outcome is recorded without what it adds, a chain step, a compensation or a result delivery it cannot store (the `FollowUpJobsDropped` error).

## Retries

```csharp
cronlyn.AddSyncInvoicesJob(job => job.Retry = RetryPolicy
    .Exponential(attempts: 5, initialDelay: TimeSpan.FromSeconds(2), jitter: 0.2)
    .DoNotRetry<ValidationException>());
```

- `attempts` counts every attempt, the first included. With the policy above, a job that throws an `HttpRequestException` every time is attempted 5 times, with delays of 2, 4, 8 and 16 seconds between attempts.
- `jitter: 0.2` varies each delay randomly by up to 20% either way: the first delay is between 1.6 and 2.4 seconds.
- Every exception is retried, except those marked with `DoNotRetry`. Such an exception sends the job to `DeadLettered` at once, without retrying.
- After the last attempt, the job is `DeadLettered`.
- A retry that would fall in a time one of the job's [calendars](scheduling.md#holidays-and-calendars) blocks waits for the next allowed instant, whether the calendar skips or postpones.
- LLM jobs have their own rules: a `CRN-LLM-*` failure sends the job to `DeadLettered` without retrying, and an attempt refused with HTTP 429 does not count; see [LLM jobs](llm-jobs.md#provider-rate-limits-http-429).

Without `job.Retry`, a job uses 5 attempts, exponential from 2 seconds, with 20% jitter, and retries every exception.

`RetryPolicy.Intervals` follows a list of delays instead of a formula:

```csharp
// 4 attempts: retries after 1 minute, 5 minutes, then 30 minutes; a 5th attempt would wait 30 minutes again.
cronlyn.AddRunPipelineJob(job => job.Retry = RetryPolicy.Intervals(
    attempts: 4, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)));
```

The delay after failed attempt `n` is the `n`th of the list, and the last one repeats once the list runs out. The delays get no jitter. `DoNotRetry<T>()` works as on any policy. `Intervals` throws an `ArgumentOutOfRangeException` for fewer than 1 attempt (`attempts`), an empty list or a negative delay (`delays`).

`job.Retry` is set per job type, when the application starts. For one policy across many jobs, share a `RetryPolicy` value in your registration code:

```csharp
RetryPolicy standard = RetryPolicy.Exponential(attempts: 3, initialDelay: TimeSpan.FromSeconds(5));

cronlyn.AddSyncInvoicesJob(job => job.Retry = standard);
cronlyn.AddSyncCustomerJob(job => job.Retry = standard);
```

### Retry policy chosen at runtime

When the number of attempts or their delays come from settings that change while the application runs (a settings table your users edit, a value per tenant), register a retry policy provider. Cronlyn asks it, in a new DI scope, each time an attempt fails:

```csharp
public sealed class PipelineRetryPolicies(ISettingsStore settings) : IRetryPolicyProvider
{
    public async ValueTask<RetryPolicy?> GetPolicyAsync(RetryPolicyContext context, CancellationToken cancellationToken)
        => context.JobName == "run-pipeline"
            ? await settings.GetRetryPolicyAsync(context.RecurringJobName, cancellationToken)
            : null; // null: the job's own job.Retry applies
}

builder.Services.AddCronlyn(cronlyn => cronlyn.AddRetryPolicyProvider<PipelineRetryPolicies>());
```

- `RetryPolicyContext` carries the job name, the recurring job that created the execution (`null` for a one-off job), the number of the attempt that failed, as `JobContext.Attempt` counts it (1 for the first; it keeps counting after a [replay](#dead-letter-and-replay)) and the exception it threw.
- The answer replaces `job.Retry` for that failure only: the number of attempts, the delay and the `DoNotRetry` list. A policy whose attempts are already used up sends the job to `DeadLettered` at once.
- `null` keeps `job.Retry`. So does a provider that throws, or that is cancelled because the host stops: Cronlyn logs the warning `RetryPolicyProviderFailed` with the job name and the exception type, never its message, and the failure is never lost.
- There is one provider per application; a second `AddRetryPolicyProvider` replaces the first.
- An LLM job refused with HTTP 429 and no `Retry-After` waits the provider's delay too. [Result deliveries](integrations.md#send-a-jobs-result) keep the sending job's own `job.Retry`, and [poll triggers](integrations.md#trigger-a-job-by-polling) their own policy: Cronlyn never passes them to the provider.

The order, at each failure: the engine's own rules come first (a [throttled](#rate-limits) attempt does not count, and the engine's non-retryable codes, such as `CRN-PAYLOAD-NO-MIGRATION` and `CRN-LLM-*`, dead-letter the job). Then the provider's policy, or `job.Retry`, decides whether to retry and the delay. A `Retry-After` still replaces that delay.

## Dead letter and replay

A dead-lettered job stays in storage, with every attempt and its exception. An operator replays it from the [dashboard](dashboard.md), an agent through the `retry_job` MCP tool, or code with `IJobScheduler.RetryAsync(jobId)`. A replay starts a fresh retry budget: the job gets the policy's attempts again, and `Attempt` keeps counting (after 5 attempts, the replay is attempt 6). Every replay is recorded in the audit log.

`RetryAsync` also runs a cancelled, expired or skipped job again. It returns false, and changes nothing, for any other state or an unknown id. A succeeded job is never replayed in place: its result and its chain continuations stay what they were. To run it again, enqueue a new job with its payload (the dashboard's **Run again** does that). A replayed job has no time-to-live left: an expired job would otherwise expire again at once.

## Change a pending job

```csharp
var moved = await jobs.UpdateAsync(reminderId, runAt: meetingStart.AddMinutes(-15), payload: JsonElement.Parse("""{"userId":42}"""));
```

`UpdateAsync` changes the due time, the payload (as JSON), or both, of a job that has not started (`Scheduled` or `Enqueued`); a null argument leaves its field as it is, so a payload cannot be cleared. It returns false, and changes nothing, once the job has started or finished, or when it does not exist. The payload is checked against the job's payload type. A due time in the past makes the job due now. Each change is recorded in the audit log (`update`). Agents have the MCP tool [`update_job`](mcp.md#tools), with a dry run; they change the payload of an [exposed](mcp.md#exposed-job-types) job type only. To update the job behind an idempotency key instead of an id, see [Debounce](#debounce).

## Wait for a job

```csharp
var id = await jobs.TriggerRecurringAsync("nightly-report");
var run = await jobs.WaitForCompletionAsync(id, timeout: TimeSpan.FromMinutes(5));
if (run is { State: JobState.Succeeded })
{
    // the report is ready
}
```

`WaitForCompletionAsync` returns the job once it is finished (`run.IsFinished`: `Succeeded`, `Skipped`, `Expired`, `Cancelled` or `DeadLettered`), or when the timeout elapses, in whatever state it is then; a timeout is not an exception. It returns null when the job does not exist or was deleted meanwhile. A job waiting for its next retry has not finished. It reads the storage at the node polling interval (every second), so it sees a job run by any node, and it follows the registered `TimeProvider`, so a test drives it with a fake clock. The `CancellationToken` stops the wait itself, not the job.

## Change many jobs at once

Three calls take a `JobFilter` and change every job that matches, returning how many they changed:

| Call | Without `State` | With `State` |
| --- | --- | --- |
| `RetryManyAsync` | Dead-lettered jobs | `DeadLettered`, `Cancelled`, `Expired` or `Skipped`, as `RetryAsync`; another state is refused with `CRN-INVALID-REQUEST` |
| `CancelManyAsync` | Waiting and running jobs, as `CancelAsync` | Only `Scheduled`, `Enqueued` or `Running`; another state is refused with `CRN-INVALID-REQUEST` |
| `DeleteManyAsync` | Jobs in any state | Jobs in that state |

Every criterion of `JobFilter` is optional and they combine: `JobName`, `Queue` and `RecurringJobName` match exactly, `NodeId` is the node that claimed the job last, and the time range is on the job's creation time, `CreatedBefore` excluded. A filter without any criterion is refused with `CRN-INVALID-REQUEST`: changing every job has to be spelled out. Each call walks the matching jobs oldest first, and leaves out jobs created after it started, so each job is changed once, even one that still matches afterwards. Each job gets its own audit entry (`retry`, `cancel`, `delete`), so the log answers "who did this to this job" for every job. A job another caller changes at the same time is skipped and not counted.

### Replay dead-lettered jobs in bulk

After an outage, many jobs can be dead-lettered at once:

```csharp
var replayed = await jobs.RetryManyAsync(new JobFilter
{
    JobName = "sync-invoices",
    CreatedAtOrAfter = DateTimeOffset.Parse("2026-12-04T11:00:00Z"),
    CreatedBefore = DateTimeOffset.Parse("2026-12-04T13:00:00Z"),
});
```

`Tags` keeps the jobs that carry every [tag](jobs.md#tags) it lists, so `Tags = new Dictionary<string, string> { ["order"] = "981" }` replays the jobs of one order. Each job gets a fresh retry budget, as with `RetryAsync`. Give a `State` to run again cancelled, expired or skipped jobs instead.

### Cancel or delete many jobs

```csharp
var cancelled = await jobs.CancelManyAsync(new JobFilter { JobName = "send-newsletter", State = JobState.Enqueued });
var deleted = await jobs.DeleteManyAsync(new JobFilter { JobName = "import-catalog", CreatedBefore = DateTimeOffset.Parse("2026-12-03T00:00:00Z") });
```

`CancelManyAsync` returns how many jobs it cancelled or asked to stop (running ones stop within a second).

### Read jobs a page at a time

```csharp
var page = await jobs.QueryJobsAsync(new JobFilter { JobName = "import-catalog", State = JobState.Succeeded }, limit: 100);
// page.Items, then QueryJobsAsync(filter, page.NextCursor) until NextCursor is null
```

Pages come newest first (by creation time, then id), 50 jobs by default; a `limit` outside 1 to 500 is refused with `CRN-INVALID-REQUEST`.

The dashboard's **Retry all**, the MCP tools `retry_jobs` and `cancel_jobs`, and the HTTP API's [bulk routes](api.md#bulk-routes) go through the same rules, a page of at most 50 jobs per call.

## Idempotency keys

```csharp
await jobs.EnqueueAsync<ChargeOrder>(payload, new EnqueueOptions { IdempotencyKey = "order-981" });
```

Enqueuing the same job again with the same key within 24 hours of the first enqueue creates nothing new: the call returns the id of the existing job, whatever its state. A key only deduplicates jobs with the same job name. Change the window with `cronlyn.IdempotencyWindow`.

A key belongs to the last job created with it. Once that job is older than the window, the next enqueue creates a new job, which takes the key over; deleting the job frees the key. So when the window changes between deployments, the answer is still the last job created with the key, never an older one, on every storage provider.

### Debounce

```csharp
await jobs.ScheduleAsync<ReindexDocument>(payload, TimeSpan.FromSeconds(30), new EnqueueOptions { IdempotencyKey = "doc-42", Debounce = true });
```

`Debounce` needs an `IdempotencyKey`: without one, the call is refused with `CRN-INVALID-REQUEST`. With `Debounce = true`, a call whose key finds a job that has not started yet (`Scheduled` or `Enqueued`) updates that job instead of leaving it as it was: it gets the call's payload and due time, and the call returns its id. A burst of edits to document 42 thus runs one reindex, 30 seconds after the last edit, with the last payload. Once the job has started, the next call creates a new job, which takes the key over, so the last change is never lost.

## Timeouts

```csharp
cronlyn.AddGeneratePdfJob(job => job.Timeout = TimeSpan.FromSeconds(30));
```

When an execution exceeds its timeout, its `CancellationToken` is cancelled and the attempt is recorded as `TimedOut`. A timed-out attempt counts toward the retry policy. Jobs have no timeout by default.

Pass the `CancellationToken` to every async call, or timeouts and cancellation cannot stop the work. The analyzer warns when you forget: `CRN020: Pass the CancellationToken to support timeouts and cancellation`, with a code fix that adds it.

## Cancellation

`IJobScheduler.CancelAsync(jobId)` cancels a job and returns what it did: `CancelResult.Cancelled` when the job had not started (it never runs), `Requested` when it is running (its `CancellationToken` is signalled within a second, on whichever node runs it, and its state becomes `Cancelled`), `AlreadyFinished` or `NotFound`, which change nothing. The request is kept in the storage: if the node running the job cannot hear it (cut off, then declared dead) and the job is released, the next attempt is cancelled the same way, on the node that picked it up.

## Graceful shutdown

When the host receives a shutdown signal, the node stops picking up jobs. Running jobs get the host's shutdown timeout (`HostOptions.ShutdownTimeout`) to finish. Jobs still running after that have their `CancellationToken` signalled and are released, and another node picks them up. A released attempt does not count toward the retry policy. If the storage is down at that point, the node logs `NodeStopNotRecorded` and the host still stops: the node is left `Active`, and once it goes silent the other nodes release the jobs it held.

## Concurrency limits

```csharp
// At most 2 "generate-pdf" jobs at a time, across all nodes
cronlyn.AddGeneratePdfJob(job => job.MaxConcurrency = 2);

// At most 1 "sync-customer" job at a time per customer
cronlyn.AddSyncCustomerJob(job => job.LimitConcurrency(1, perKey: p => p.CustomerId.ToString()));
```

Limits hold across all nodes. With a per-key limit, jobs for customer 42 run one after the other while the job for customer 7 runs alongside them.

Each node also runs at most `cronlyn.Node.Workers` jobs at a time, whatever their type: 5 per processor, at most 20, by default.

## Rate limits

```csharp
// At most 100 "send-sms" executions per minute, across all nodes
cronlyn.AddSendSmsJob(job => job.RateLimit(100, per: TimeSpan.FromMinutes(1)));

// At most 10 "sync-customer" executions per minute per customer
cronlyn.AddSyncCustomerJob(job => job.RateLimitKey(p => p.CustomerId.ToString()).RateLimit(10, per: TimeSpan.FromMinutes(1)));
```

A concurrency limit caps how many executions run at once; a rate limit caps how many start per window, however short they are. Windows are fixed and aligned on the UTC clock: a one-minute window starts at second 0, a one-hour window at minute 0. The limit holds across all nodes: each execution takes its place in a counter in storage, in one atomic increment, before the job runs.

A job over the limit does not run: its attempt is recorded as `Throttled`, with `cronlyn.throttled` = `rate-limit` in its metadata, and the job is `Scheduled` again at the start of the next window. It is not a failure: the attempt does not count toward the [retry policy](#retries). With a rate-limit key, each key has its own counter: when customer 42 has used its 10 executions of the minute, a job for customer 7 still runs.

`RateLimitKey` is the key of every per-window limit of the job: with `Cronlyn.AI`, the model's [tokens per minute](llm-jobs.md#apply-the-limit-per-tenant) use it too.

## Queues and priority

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.Queues = ["critical", "default"];
    cronlyn.AddChargeOrderJob(job => job.Queue = "critical");
});
```

Queues are listed by priority: a free worker always takes the next job from `critical` before `default`, so a busy `critical` queue can hold back `default`. Jobs without a queue go to `default`.

### Pause a queue

```csharp
await jobs.PauseQueueAsync("emails", reason: "Mail provider outage, INC-4521"); // no job of "emails" starts, on any node
await jobs.ResumeQueueAsync("emails");  // its waiting jobs start again, in their usual order
```

A paused queue still accepts jobs: they wait, and their [time-to-live](#time-to-live) keeps running. Running jobs finish. Every node reads which queues are paused at each poll, so a pause holds on all nodes within a second. `GetQueuesAsync` lists the queues the application knows (`Queues`, the queues of its jobs and `default`), in priority order, each with `IsPaused` and, while paused, `PauseReason`, `PausedBy` and `PausedAt`. The reason is optional, at most 500 characters, and cleared on resume; the dashboard, the MCP tools `list_queues` and `get_health`, the API and the diagnosis show it. Each pause and resume is recorded in the audit log (`pause-queue`, `resume-queue`, the queue as target, the reason in the arguments). The dashboard's [Queues page](dashboard.md#pages-and-navigation) has the same **Pause** and **Resume** buttons, and agents have the MCP tool [`pause_queue`](mcp.md#tools). Pausing one recurring job instead is in [Scheduling](scheduling.md#manage-recurring-jobs-at-runtime).

### Share the workers between tenants

In a multi-tenant app, one tenant that enqueues 10,000 jobs should not make every other tenant wait for them. Give each job the tenant it runs for:

```csharp
await jobs.EnqueueAsync<SendOtp>(payload, new EnqueueOptions { Tenant = "acme" });
```

Once a queue has held a job with a tenant, its workers are shared round-robin between tenants: a free worker takes the next job of the tenant served least recently, then of the next one, and so on. With 1 worker, 4 jobs of `acme` waiting and 2 of `globex` due after them, the jobs run for `acme`, `globex`, `acme`, `globex`, `acme`, `acme`. Within a tenant, jobs keep their usual order (by due time), and a tenant with nothing to run is skipped. The jobs without a tenant share one turn, like one more tenant. Queue priority comes first: `critical` is still emptied before `default`, and the round-robin applies inside each queue.

The tenant is stored on the job (`JobExecution.Tenant`). A queue that never held a job with a tenant is claimed exactly as before, at no extra cost. The tenant cannot be empty. Retries, releases and replays keep the job's tenant; chain continuations do not inherit it.

Every storage provider shares the workers the same way, across all the nodes: each remembers, per queue and tenant, the claim that served the tenant last. With EF Core it is the `tenants` table (and the `Tenant` column of `jobs`, indexed with the state, queue and due time); with Redis, each tenant's jobs wait in their own sets and `tenants:{queue}` holds the turns. Concurrency limits, roles and time-to-live apply as usual.

## Time-to-live

```csharp
await jobs.EnqueueAsync<SendOtp>(payload, new EnqueueOptions { TimeToLive = TimeSpan.FromMinutes(5) });
```

A job still waiting when its time-to-live runs out is not executed: its state becomes `Expired`. Use it for work that is useless when late, such as a one-time password. It can also be set for every job of a type with `job.TimeToLive`.

## Why didn't a job run?

```csharp
var diagnosis = await jobs.DiagnoseAsync("nightly-report");   // or DiagnoseAsync(jobId) for one execution: null when it does not exist
foreach (var finding in diagnosis.Findings)
{
    Console.WriteLine($"{finding.Check}: {finding.Message}");
}
```

`DiagnoseAsync` answers from what storage holds, without changing anything. Asked for a job name, it looks at the job's [recurring jobs](scheduling.md#recurring-jobs-and-their-names), if any (each finding about one names it), and at the job's latest waiting execution (or its latest one); asked for an execution id, at that execution. Each finding names its check and says what it found, with the times and limits involved, the most blocking first. No finding means nothing holds the job back.

| Check | Found when |
| --- | --- |
| `Paused` | The recurring job is paused; the finding gives who paused it, when, and the reason |
| `QueuePaused` | The job's [queue is paused](#pause-a-queue), with its reason |
| `Misfired` | The recurring job's last occurrence has no execution: missed while no node was up, found later than its misfire threshold, and not caught up by the [misfire policy](scheduling.md#misfires) |
| `OverlapSkipped` | The last occurrence was skipped because the previous run was still running |
| `CalendarSkipped` | The last occurrence fell on a time one of its [calendars](scheduling.md#holidays-and-calendars) skips |
| `Postponed` | The execution, or the recurring job's last occurrence, is postponed by a calendar to a later time |
| `Ended` | The recurring job has ended: its `EndAt` has passed or it reached its `MaxOccurrences` |
| `NoLiveNode` | No node is alive, none has the roles the job requires, or none [claims its queue](storage-and-clustering.md#queues-per-node) |
| `ConcurrencyLimit` | The job already runs its `MaxConcurrency` executions |
| `RateLimit` | The job's [rate limit](#rate-limits) is reached for the current window, or held its last attempt back |
| `LlmRateLimit` | The model's tokens per minute, the provider's HTTP 429 or a batch window held the last attempt back ([LLM jobs](llm-jobs.md)) |
| `CostLimit` | The queue's daily LLM cost limit held the last attempt back |
| `LlmBudget` | The execution used its whole token budget and was dead-lettered |
| `Expired` | The execution waited longer than its [time-to-live](#time-to-live) |
| `NotDueYet` | The execution, or the recurring job's next occurrence, is not due yet (left out next to `Postponed`, which already gives the due time) |

The same answer is on the dashboard's job page, in a **Why it does not run** panel checked every second, and agents get it from the MCP tool [`diagnose_job`](mcp.md#tools) (`jobs:read`). To understand a failure instead, see [Failure diagnosis](mcp.md#failure-diagnosis).

## Middleware

A middleware runs around every execution, with the job context:

```csharp
public sealed class TenantMiddleware(ITenantAccessor tenants) : IJobMiddleware
{
    public async Task InvokeAsync(JobContext context, JobDelegate next)
    {
        if (!tenants.IsActive(context))
        {
            return; // next() not called: the execution is recorded as Skipped
        }

        using (tenants.BeginScope(context))
        {
            await next(context);
        }
    }
}
```

```csharp
cronlyn.UseMiddleware<TenantMiddleware>();
```

Middlewares run in the order they are registered, inside the execution's DI scope. Not calling `next` skips the execution, which is recorded as `Skipped`. A middleware is the only way to wrap an execution: it covers run conditions, tenancy, correlation ids, culture and custom auditing. To capture a value when the job is created (the request's correlation id or culture) and read it back here, pair it with an [enqueue filter](#enqueue-filters).

## Lifecycle hooks

Cronlyn has one hook per moment of a job's life:

| Moment | Hook | Can change the job? | Runs in |
| --- | --- | --- | --- |
| Before the job is stored | [`IEnqueueFilter`](#enqueue-filters) | Yes: its tags and tenant, or veto it by throwing | The DI scope of the code that creates the job |
| Around each attempt | [`IJobMiddleware`](#middleware) | Yes: skip it, fail it, wrap it | The execution's DI scope |
| After a state change is recorded | [`IJobEventHandler`](#job-events) | No | A new DI scope per event |

Code that must run with the job, and may fail it, is a middleware. A reaction to something that already happened (a metric, a cache to clear, a message to a team) is an event handler.

### Enqueue filters

```csharp
using System.Globalization;

public sealed class CaptureCulture : IEnqueueFilter
{
    public Task OnEnqueueAsync(EnqueueContext context, CancellationToken cancellationToken)
    {
        context.SetTag("culture", CultureInfo.CurrentCulture.Name);
        return Task.CompletedTask;
    }
}

public sealed class ApplyCulture : IJobMiddleware
{
    public async Task InvokeAsync(JobContext context, JobDelegate next)
    {
        if (context.Tags.TryGetValue("culture", out var culture))
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        }

        await next(context);
    }
}
```

```csharp
cronlyn.AddEnqueueFilter<CaptureCulture>();
cronlyn.UseMiddleware<ApplyCulture>();
```

An enqueue filter runs before Cronlyn stores a new job, in registration order. It sees the job's name, payload (JSON), queue, due time and, for a recurring occurrence, the recurring job's name; it reads the tags set so far, adds or replaces one with `SetTag` and sets the tenant. `SetTag` checks the tag at once against the [rules](jobs.md#tags) and throws `CronlynException` `CRN-INVALID-REQUEST` for a bad one, so nothing is stored. It runs for every job created through `IJobScheduler` (enqueue, schedule, trigger, the first step of a chain, each fan-out branch, backfill, and the dashboard and MCP server, which use it) and for each recurring occurrence a node creates. It runs before deduplication, so a call that an [idempotency key](#idempotency-keys) turns into "return the existing job" runs it too. Continuations and compensations do not run it: they inherit the tags and tenant of the job they follow. Retries and replays are the same job.

The filter is resolved from the DI scope of the code that creates the job, so it can read the current request (`IHttpContextAccessor`, your scoped tenant accessor). A node creates recurring occurrences in a scope of its own, with no request. Several nodes can try to create the same occurrence, and the storage keeps the first: a filter can run on more than one node for one occurrence, so it must not have side effects beyond the context it changes.

To refuse a job, throw: the exception reaches the caller of `EnqueueAsync` and nothing is stored. A refused recurring occurrence is stored as `Skipped`, with `cronlyn.skip_reason` = `vetoed: <message>` in its metadata, like a [holiday](scheduling.md#holidays-and-calendars): the occurrence still has exactly one execution, and [health checks](observability.md#per-job-health) see it.

### Job events

```csharp
public sealed class NotifyOwner(IOwnerNotifier owners) : IJobEventHandler
{
    public Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken)
        => jobEvent.Kind == JobEventKind.DeadLettered
            ? owners.NotifyAsync(jobEvent.JobName, jobEvent.ExceptionMessage, cancellationToken)
            : Task.CompletedTask;
}
```

```csharp
cronlyn.AddEventHandler<NotifyOwner>();
```

An event handler is told about each change of an existing job's state, once the storage has recorded it. A job is born in its first state (enqueued, scheduled, or skipped for an overlap, a holiday or a refused occurrence) without an event:

| `Kind` | Raised when | By |
| --- | --- | --- |
| `Started` | A node claimed the job and starts attempt `Attempt` | That node |
| `Succeeded` | The attempt's success is recorded | The node that ran it |
| `RetryScheduled` | A failed or timed-out attempt is recorded and another attempt is due at `NextAttemptAt` | The node that ran it |
| `DeadLettered` | The job failed for good | The node that ran it |
| `Cancelled` | The cancellation is recorded | The caller of `CancelAsync` for a job that had not started, the running node otherwise |
| `Skipped` | A middleware skipped the execution | The node that ran it |
| `Expired` | The job's [time-to-live](#time-to-live) ran out | The node that expired it |

Every failed or timed-out attempt raises exactly one of `RetryScheduled` and `DeadLettered`, with its `Attempt`, its `Outcome` (`Failed` or `TimedOut`), its exception type and its message ([secrets redacted](mcp.md#secret-redaction)). Every event carries the job id, the job name, the queue, the tenant, the recurring job's name if any, the [tags](jobs.md#tags) and the time `At`. A promotion from `Scheduled` to `Enqueued`, a debounce, a throttled or released attempt, a replay, a delete and a [misfire](scheduling.md#misfires) (counted by `cronlyn.jobs.misfired`) raise no event.

What handlers can count on:

- **After the storage, never before.** An event is raised by the process that made the change, once the storage confirmed it. An outcome recorded late, after a storage outage, raises its event then.
- **At most once.** Events are not stored: a process that crashes, or whose shutdown outlasts `HostOptions.ShutdownTimeout`, loses the events it had not handled yet. To tell people about failures reliably, use [alerts](alerts.md), which work from the storage.
- **In order, per process.** Each process runs its events on one background loop, in the order it recorded the changes, and gives each event to the handlers in registration order. Across processes there is no order, and no process hears another's events; `At` and `Attempt` let you sort them.
- **Its own DI scope.** Each handler call gets a new scope, disposed after it.
- **Failures stay in the handler.** An exception is logged as `JobEventHandlerFailed` (warning) and the next handler runs; the job is never affected.
- **A slow handler never slows a job.** Up to 10,000 events wait for the handlers; past that, new events are dropped and `JobEventsDropped` is logged once a minute with the count.
- **Tests wait for them.** `IJobScheduler.WaitUntilIdleAsync` returns once the handlers have run every event raised so far.

To follow the events of the whole cluster from outside the process, use the HTTP API's [event stream](api.md#event-stream): it reads the same kinds of change from the storage, so it sees every node's jobs, and resumes after a disconnect.

## One execution per cron occurrence

With a recurring job registered on 3 nodes, each occurrence still creates exactly one execution. The nodes agree through the storage; see [Storage and clustering](storage-and-clustering.md#multi-node).
