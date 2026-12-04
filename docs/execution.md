# Execution and reliability

Cronlyn's delivery guarantee is **at least once**: a job can run more than once, for example when a node dies in the middle of a run and the job is picked up again. [Idempotency keys](#idempotency-keys) prevent the same job from being enqueued twice, not from running twice: for an "exactly once" effect, make the job itself idempotent, for example by using `JobContext.JobId` as a deduplication key in your own writes. A failing job is retried by an explicit policy, then set aside in the dead letter state.

## Job states

| State | Meaning |
| --- | --- |
| `Scheduled` | Waiting for its time, or for its next retry |
| `Enqueued` | Due, waiting for a worker |
| `Running` | Running on a node |
| `Succeeded` | Finished without error |
| `Skipped` | Not run: an overlapping cron occurrence, or a [middleware](#middleware) decided to skip it |
| `Expired` | Not run: it waited longer than its [time-to-live](#time-to-live) |
| `Cancelled` | Stopped on request |
| `DeadLettered` | Failed for good; can be replayed by hand |

Each attempt is recorded with its outcome and exception. `TimedOut` is the outcome of an attempt, not a job state.

If the storage is down when an attempt ends, the node keeps the outcome and tries again to record it, after 1, 2, 4, 8 and 16 seconds and then every 30 seconds, until the storage answers; the job stays `Running` meanwhile. The outcome is recorded once the storage is back, unless the node was declared dead in the meantime and the job released, in which case it is discarded (the job runs again elsewhere).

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
- LLM jobs have their own rules: a `CRN-LLM-*` failure sends the job to `DeadLettered` without retrying, and an attempt refused with HTTP 429 does not count; see [LLM jobs](llm-jobs.md#provider-rate-limits-http-429).

Without `job.Retry`, a job uses 5 attempts, exponential from 2 seconds, with 20% jitter, and retries every exception.

## Dead letter and replay

A dead-lettered job stays in storage, with every attempt and its exception. An operator replays it from the [dashboard](dashboard.md), an agent through the `retry_job` MCP tool, or code with `IJobScheduler.RetryAsync(jobId)`. A replay starts a fresh retry budget: the job gets the policy's attempts again, and `Attempt` keeps counting (after 5 attempts, the replay is attempt 6). Every replay is recorded in the audit log.

### Replay dead-lettered jobs in bulk

After an outage, many jobs can be dead-lettered at once. `IJobScheduler.RetryManyAsync` replays every dead-lettered job that matches a filter and returns how many it replayed:

```csharp
var replayed = await jobs.RetryManyAsync(new RetryFilter
{
    JobName = "sync-invoices",
    CreatedAtOrAfter = DateTimeOffset.Parse("2026-12-04T11:00:00Z"),
    CreatedBefore = DateTimeOffset.Parse("2026-12-04T13:00:00Z"),
});
```

Every criterion is optional and they combine; the name and queue match exactly, the time range is on the job's creation time, `CreatedBefore` excluded. Each job gets a fresh retry budget, as with `RetryAsync`, and its own `retry` entry in the audit log, so the log answers "who replayed this job" for every job. A job that another caller replays at the same time is skipped and not counted. The dashboard's **Retry all** and the MCP tool `retry_jobs` replay through the same rules.

## Idempotency keys

```csharp
await jobs.EnqueueAsync<ChargeOrder>(payload, new EnqueueOptions { IdempotencyKey = "order-981" });
```

Enqueuing the same job again with the same key within 24 hours of the first enqueue creates nothing new: the call returns the id of the existing job, whatever its state. A key only deduplicates jobs with the same job name. Change the window with `cronlyn.IdempotencyWindow`.

## Timeouts

```csharp
cronlyn.AddGeneratePdfJob(job => job.Timeout = TimeSpan.FromSeconds(30));
```

When an execution exceeds its timeout, its `CancellationToken` is cancelled and the attempt is recorded as `TimedOut`. A timed-out attempt counts toward the retry policy. Jobs have no timeout by default.

Pass the `CancellationToken` to every async call, or timeouts and cancellation cannot stop the work. The analyzer warns when you forget: `CRN020: Pass the CancellationToken to support timeouts and cancellation`, with a code fix that adds it.

## Cancellation

`IJobScheduler.CancelAsync(jobId)` cancels a job. A job that has not started yet never runs. If it is running, its `CancellationToken` is signalled within a second, on whichever node runs it. The job's state becomes `Cancelled`.

## Graceful shutdown

When the host receives a shutdown signal, the node stops picking up jobs. Running jobs get the host's shutdown timeout (`HostOptions.ShutdownTimeout`) to finish. Jobs still running after that have their `CancellationToken` signalled and are released, and another node picks them up. A released attempt does not count toward the retry policy.

## Concurrency limits

```csharp
// At most 2 "generate-pdf" jobs at a time, across all nodes
cronlyn.AddGeneratePdfJob(job => job.MaxConcurrency = 2);

// At most 1 "sync-customer" job at a time per customer
cronlyn.AddSyncCustomerJob(job => job.LimitConcurrency(1, perKey: p => p.CustomerId.ToString()));
```

Limits hold across all nodes. With a per-key limit, jobs for customer 42 run one after the other while the job for customer 7 runs alongside them.

Each node also runs at most `cronlyn.Node.Workers` jobs at a time, whatever their type: 5 per processor, at most 20, by default.

## Queues and priority

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.Queues = ["critical", "default"];
    cronlyn.AddChargeOrderJob(job => job.Queue = "critical");
});
```

Queues are listed by priority: a free worker always takes the next job from `critical` before `default`, so a busy `critical` queue can hold back `default`. Jobs without a queue go to `default`.

### Share the workers between tenants (v2)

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

Middlewares run in the order they are registered, inside the execution's DI scope. Not calling `next` skips the execution, which is recorded as `Skipped`. This one extension point covers run conditions, tenancy, correlation ids, culture and custom auditing.

## One execution per cron occurrence

With a recurring job registered on 3 nodes, each occurrence still creates exactly one execution. The nodes agree through the storage; see [Storage and clustering](storage-and-clustering.md#multi-node).
