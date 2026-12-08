# Coming from TickerQ

This page is for .NET developers who run TickerQ today and want to know what moving to Cronlyn involves: what each TickerQ concept becomes, the same code in both, the defaults that differ, and how to switch without losing jobs. Facts about TickerQ were checked on 2026-12-05 against TickerQ 5.x and its documentation, and TickerQ 10.4.0, the last MIT release and the version most migrations start from, against its [NuGet package](https://www.nuget.org/packages/TickerQ/10.4.0); each one links to its source.

## Concepts

| TickerQ | Cronlyn | Note |
| --- | --- | --- |
| `[TickerFunction("Name")]` on a method, or a class that implements `ITickerFunction` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/defining-jobs)) | `[CronlynJob("name")]` on a class that implements `IJob` | A job is a class; a job without a payload can also be a lambda, see [Delegate jobs](jobs.md#delegate-jobs). In both, the name is the stored identity: keep it stable ([Names](jobs.md#names)) |
| The source generator writes dispatch code from the attribute's name; classes are registered with `MapTicker<T>()` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/defining-jobs)) | The source generator writes one `Add<ClassName>Job()` method per job, which you call in `AddCronlyn` | See [Registration](jobs.md#registration) |
| `TickerFunctionContext<TRequest>`, read with `context.Request` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/defining-jobs)) | `IJob<TPayload>`: the payload is the first parameter of `ExecuteAsync` | See [Payloads](jobs.md#payloads) |
| `ITimeTickerManager<TimeTickerEntity>.AddAsync` with `ExecutionTime` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduling/time-ticker)) | `IJobScheduler.EnqueueAsync` and `ScheduleAsync` | See [Run now](scheduling.md#run-now) and [Run later](scheduling.md#run-later) |
| `SeedCronTickers` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduling/cron-ticker)) | `job.RunOn(cron, timeZone)` in the job's registration | See [Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule) |
| `ICronTickerManager<CronTickerEntity>.AddAsync`, `UpdateAsync`, `DeleteAsync` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/managers)) | `AddOrUpdateRecurringAsync`, `RemoveRecurringAsync` | A recurring job is identified by its name; see [Add or update](scheduling.md#add-or-update) |
| `SetEnabledAsync(cronId, false)` and cron `RunNowAsync` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/managers)) | `PauseRecurringAsync`, `ResumeRecurringAsync`, `TriggerRecurringAsync` | See [Pause, resume, trigger](scheduling.md#pause-resume-trigger) |
| `TickerFunctionContext.RetryCount` ([TickerQ 10.4.0 package](https://www.nuget.org/packages/TickerQ/10.4.0)) | `JobContext.Attempt` | `Attempt` = `RetryCount` + 1, and `JobId` is the same for every attempt of one execution; see [The job context](jobs.md#the-job-context) |
| `services.MapTicker("name", delegate)` ([TickerQ 10.4.0 package](https://www.nuget.org/packages/TickerQ/10.4.0)) | `cronlyn.AddJob("name", (context, cancellationToken) => ...)` | See [Delegate jobs](jobs.md#delegate-jobs) |
| `ITickerQHostScheduler`, its `IsRunning`, and `app.UseTickerQ(TickerQStartMode.Immediate)` ([TickerQ 10.4.0 package](https://www.nuget.org/packages/TickerQ/10.4.0)) | `ICronlynNode.IsRunning`, and `ICronlynNode.StopAsync` to stop the node alone | Cronlyn's hosted service starts with the host, so there is no start mode; see [The current node](storage-and-clustering.md#the-current-node) |
| `Retries` and `RetryIntervals` in seconds, on each job or schedule ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-lifecycle)) | `job.Retry = RetryPolicy.Intervals(attempts, delays...)`, the last delay repeating; per job type, or at each failure from an `IRetryPolicyProvider` | `attempts` counts the first attempt; see [Retries](execution.md#retries) |
| `TimeoutSeconds` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-lifecycle)) | `job.Timeout` | See [Timeouts](execution.md#timeouts) |
| `SkipIfAlreadyRunning` on a cron ticker ([TickerQ docs](https://tickerq.net/docs/5.x/guides/cron-overlap)) | `job.Overlap`: `Skip`, `Allow`, `BufferOne` or `CancelPrevious` | See [Overlapping runs](scheduling.md#overlapping-runs) |
| `maxConcurrency` on the function, `WithMaxConcurrency` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/defining-jobs)) | `job.MaxConcurrency`, `job.LimitConcurrency(n, perKey: ...)` | See [Concurrency limits](execution.md#concurrency-limits) |
| `WhenMissed` and `CatchUp` on a `CronSchedule` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/reliability)) | `job.Misfire` and `cronlyn.MisfireThreshold` | See [Misfires](scheduling.md#misfires) |
| Schedule policies, `UsingPolicy("Business hours")` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduling/cron-ticker)) | Calendars: `AddCalendar`, `SkipOn`, `PostponeOn` | See [Holidays and calendars](scheduling.md#holidays-and-calendars) |
| `AddChainAsync` with `StartWith` and `Then` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-chaining)) | `jobs.Chain().Then<T>()` | See [Continuations](workflows.md#continuations) |
| `RunCondition.OnFailure` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-chaining)) | `CompensateWith<T>()`, enqueued when the job is dead-lettered | See [Compensation](workflows.md#compensation) |
| `ThenMany` joined by `ThenAfterAll` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-chaining)) | `FanOut<T>(...).FanIn<T>()` on `FanOutScheduler`, after `cronlyn.AddFanOut()` | See [Fan-out and fan-in](workflows.md#fan-out-and-fan-in) |
| `StageAsync` with `UseApplicationDbContext` ([TickerQ docs](https://tickerq.net/docs/5.x/entity-framework/transactional-scheduling)) | `EnqueueAsync` inside your DbContext's transaction | See [Enqueue in the same transaction as your data](storage-and-clustering.md#enqueue-in-the-same-transaction-as-your-data) |
| `CancelAsync` for pending work, `RequestCancellationAsync` for running work ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-lifecycle)) | `CancelAsync(jobId)` for both | It returns `Cancelled`, `Requested`, `AlreadyFinished` or `NotFound`; see [Cancellation](execution.md#cancellation) |
| Dashboard at `/tickerq/dashboard`, `options.AddDashboard(...)` ([TickerQ docs](https://tickerq.net/docs/5.x/dashboard)) | Dashboard at `/cronlyn`, `cronlyn.AddDashboard()` and `app.MapCronlynDashboard()` | See [Dashboard](dashboard.md) |
| A licence certificate, `tickerq.tqlicense` ([TickerQ docs](https://tickerq.net/docs/5.x/getting-started/licensing)) | None | Cronlyn is MIT-licensed, dashboard included ([Cronlyn](index.md)) |

## Side by side

### Define a job

<!-- snippet: skip TickerQ API -->
```csharp
public record ChargeOrderPayload(int OrderId);

public class OrderJobs(ILogger<OrderJobs> logger)
{
    [TickerFunction("Orders.Charge", maxConcurrency: 2)]
    public Task ChargeAsync(TickerFunctionContext<ChargeOrderPayload> context, CancellationToken ct)
    {
        logger.LogInformation("Charge order {OrderId}", context.Request.OrderId);
        return Task.CompletedTask;
    }
}
```

```csharp
cronlyn.AddChargeOrderJob(job => job.MaxConcurrency = 2); // maxConcurrency moves from the attribute to the registration

public sealed record ChargeOrderPayload(int OrderId);

[CronlynJob("charge-order")] // the function name becomes the job name, stored with every job
public sealed class ChargeOrder(ILogger<ChargeOrder> logger) : IJob<ChargeOrderPayload>
{
    public Task ExecuteAsync(ChargeOrderPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Charge order {OrderId}", payload.OrderId);
        return Task.CompletedTask;
    }
}
```

A TickerQ function is a method; a Cronlyn job is a class, created in a new DI scope for each execution ([Dependency injection](jobs.md#dependency-injection)). TickerQ's `maxConcurrency` applies on each host and "is not a distributed lock across servers" ([TickerQ docs](https://tickerq.net/docs/5.x/guides/defining-jobs)); Cronlyn's `MaxConcurrency` holds across all nodes ([Concurrency limits](execution.md#concurrency-limits)).

### Enqueue now or later

<!-- snippet: skip TickerQ API -->
```csharp
var result = await manager.AddAsync(new TimeTickerEntity
{
    Function = "Orders.Charge",
    ExecutionTime = DateTime.UtcNow.AddMinutes(10),
    Request = TickerHelper.CreateTickerRequest(new ChargeOrderPayload(981))
}, cancellationToken);

if (!result.IsSucceeded)
    throw result.Exception;
```

```csharp
// Typed by the job class, no function name string; a refused call throws instead of returning a result to check.
JobId id = await jobs.EnqueueAsync<ChargeOrder>(new ChargeOrderPayload(981));
await jobs.ScheduleAsync<ChargeOrder>(new ChargeOrderPayload(981), TimeSpan.FromMinutes(10));
```

TickerQ takes a UTC `DateTime` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduling/time-ticker)); `ScheduleAsync` takes a delay or a `DateTimeOffset`. The payload is passed as an object, and a payload that does not match the job's payload type fails the build with `CRN031` ([Run now](scheduling.md#run-now)).

### Recurring job in a time zone

<!-- snippet: skip TickerQ API -->
```csharp
builder.Services.AddTickerQ(options =>
{
    options.SeedCronTickers(crons => crons
        .Add(cron => cron
            .WithExpression("0 2 * * *")
            .InTimeZone("Europe/Brussels")
            .StartWith("Reports.Nightly")));
});
```

```csharp
cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
```

Both read cron expressions of 5 fields, or 6 with seconds first ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduling/cron-ticker), [Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule)). Without a time zone, TickerQ uses the scheduler time zone and Cronlyn uses UTC; see [What behaves differently](#what-behaves-differently).

### Recurring jobs created at runtime

<!-- snippet: skip TickerQ API -->
```csharp
var result = await cronTickerManager.AddAsync<SyncCustomerJob>(
    CronSchedule.From("0 6 * * 1-5")
        .InTimeZone("Europe/Brussels"),
    cancellationToken);

if (!result.IsSucceeded)
    throw result.Exception;
```

```csharp
// Created at runtime and named, so a second call updates it instead of adding a duplicate.
RecurringJobChange change = await jobs.AddOrUpdateRecurringAsync<SyncCustomer>(
    "sync-customer-42",
    new RecurringSchedule { Cron = "0 6 * * 1-5", TimeZone = "Europe/Brussels" },
    new SyncCustomerPayload(42));
```

In TickerQ, function-name equality does not deduplicate dynamic schedules: you save the returned definition ID and update that record ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduling/cron-ticker)). In Cronlyn the name is the key: the same call creates the recurring job, updates it, or returns `Unchanged` and writes nothing ([Add or update](scheduling.md#add-or-update)).

### Retries

<!-- snippet: skip TickerQ API -->
```csharp
await manager.AddAsync(new TimeTickerEntity
{
    Function = "Orders.Charge",
    Request = TickerHelper.CreateTickerRequest(new ChargeOrderPayload(981)),
    Retries = 4,
    RetryIntervals = RetryPolicy.Exponential(baseSeconds: 2, retries: 4) // [2, 4, 8, 16]
}, cancellationToken);
```

```csharp
// 5 attempts in all (TickerQ's 4 retries plus the first run), 2 s, 4 s, 8 s, 16 s apart, give or take 20%.
cronlyn.AddChargeOrderJob(job => job.Retry = RetryPolicy.Exponential(
    attempts: 5, initialDelay: TimeSpan.FromSeconds(2), jitter: 0.2));
```

Both wait 2, 4, 8 and 16 seconds. TickerQ's `Retries = 4` means four retries after the first attempt ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-lifecycle)); Cronlyn's `attempts: 5` counts the first attempt too ([Retries](execution.md#retries)). TickerQ's `RetryIntervals` list, the last interval repeating, is `RetryPolicy.Intervals`: `Retries = 3, RetryIntervals = [60, 300, 1800]` becomes `RetryPolicy.Intervals(attempts: 4, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30))`. TickerQ sets retries on each job or schedule; in Cronlyn `job.Retry` is set per job type, and a retry policy provider chooses the policy at each failure, for example from settings your users edit ([Retry policy chosen at runtime](execution.md#retry-policy-chosen-at-runtime)).

### Skip an overlapping cron run

<!-- snippet: skip TickerQ API -->
```csharp
await cronTickerManager.AddAsync(new CronTickerEntity
{
    Function = "Sync.Hourly",
    Expression = "0 * * * *",
    SkipIfAlreadyRunning = true
}, cancellationToken);
```

```csharp
cronlyn.AddHourlySyncJob(job =>
{
    job.RunOn("0 * * * *");
    job.Overlap = OverlapPolicy.BufferOne; // leave it out to skip, the default
});
```

In Cronlyn, skipping is the default, so the line above is only needed to wait for the previous run (`BufferOne`) or to cancel it (`CancelPrevious`) instead ([Overlapping runs](scheduling.md#overlapping-runs)).

### Chain two jobs

<!-- snippet: skip TickerQ API -->
```csharp
var scheduled = await timeTickerManager.AddChainAsync(
    chain => chain
        .StartWith<ImportCatalogJob, ImportCatalogRequest>(request)
        .Then<RebuildSearchIndexJob>(),
    cancellationToken);
```

```csharp
await jobs.Chain()
    .Then<ImportCatalog>(new ImportCatalogPayload("eu"))
    .Then<RebuildSearchIndex>() // enqueued once ImportCatalog succeeds, with its result as payload
    .EnqueueAsync();
```

In TickerQ, a child reads its parent's result with `GetParentResult(...)`, separately from its own request ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-chaining)). In Cronlyn, the parent's output is the child's payload: the parent implements `IJob<TPayload, TResult>`, the child takes `TResult`, and the build checks that the types match ([Continuations](workflows.md#continuations)).

### EF Core storage and the dashboard

<!-- snippet: skip TickerQ API -->
```csharp
builder.Services.AddTickerQ(options =>
{
    options.UseLicense("tickerq.tqlicense");
    options.AddOperationalStore(store =>
        store.UseApplicationDbContext<AppDbContext>(ConfigurationType.UseModelCustomizer));
    options.AddDashboard(dashboard => dashboard.WithHostAuthentication("SchedulerOperators"));
});

var app = builder.Build();
app.UseTickerQ();
```

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseEntityFrameworkCore<AppDbContext>(); // your DbContext, Cronlyn's tables in the cronlyn schema
    cronlyn.AddDashboard();                         // part of Cronlyn, MIT
});

var app = builder.Build();
app.MapCronlynDashboard(); // at /cronlyn; local requests only until cronlyn.AddSecurity
```

TickerQ adds its mappings through a model customizer, in the schema `ticker` by default ([TickerQ docs](https://tickerq.net/docs/5.x/entity-framework)). Cronlyn's come from `modelBuilder.ApplyCronlynConfiguration()` in `OnModelCreating`, in the schema `cronlyn` (or the one you pass, `ApplyCronlynConfiguration("ops")`, as TickerQ's `CronTickerConfigurations<T>(schema)` lets you); both are created by an EF Core migration you generate ([EF Core migrations](storage-and-clustering.md#ef-core-migrations)).

## What behaves differently

- **Retries are on by default in Cronlyn.** On TickerQ's `TimeTickerEntity`, `Retries` is an `int` with no initializer ([TickerQ source](https://github.com/Arcenox-co/TickerQ/blob/main/src/TickerQ.Utilities/Entities/TimeTickerEntity.cs)), and a retry waits 30 seconds when no intervals are given ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-lifecycle)). A Cronlyn job without `job.Retry` gets 5 attempts, exponential from 2 seconds with 20% jitter, for every exception ([Retries](execution.md#retries)). A job that must not run twice after a failure needs an explicit policy.
- **`RetryPolicy.Exponential` exists in both, with other parameters.** TickerQ's `RetryPolicy.Exponential(baseSeconds, retries)` returns an array of seconds for `RetryIntervals` and does not set `Retries`; its `jitter: true` varies each interval once, when the array is created ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-lifecycle)). Cronlyn's `RetryPolicy.Exponential(attempts, initialDelay, jitter)` is the whole policy, and `jitter: 0.2` varies each delay by up to 20% either way ([Retries](execution.md#retries)). While both packages are referenced, a file that imports both namespaces has to qualify one of them.
- **A timeout is retried in Cronlyn.** In TickerQ, "timeout cancellation is terminal and does not consume the ordinary retry budget" ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-lifecycle)). In Cronlyn, a timed-out attempt is recorded as `TimedOut` and counts toward the retry policy, so it is retried like a failure ([Timeouts](execution.md#timeouts)).
- **The default time zone.** TickerQ's default `SchedulerTimeZone` is `TimeZoneInfo.Local`, and a cron without a `TimeZoneId` uses it ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduler)). A Cronlyn schedule without a time zone runs in UTC ([Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule)). A cron that relied on the host's local time needs its time zone named in `RunOn`.
- **Overlapping cron runs.** TickerQ lets runs of one cron overlap unless `SkipIfAlreadyRunning` is set, and that protection "is host-local" and "not a distributed lock" ([TickerQ docs](https://tickerq.net/docs/5.x/guides/cron-overlap)). Cronlyn skips an occurrence while the previous run of the same recurring job is running, by default; with `BufferOne` and `CancelPrevious`, the storage never lets two runs be `Running` at once, across nodes ([Overlapping runs](scheduling.md#overlapping-runs)).
- **Occurrences missed during downtime.** TickerQ does not create cron slots missed while no scheduler was available (`CronCatchUpMode.Skip`, the default), and an occurrence already stored runs once when capacity returns ([TickerQ docs](https://tickerq.net/docs/5.x/guides/reliability)). Cronlyn's default misfire policy, `RunOnce`, creates one catch-up execution whatever the number missed, for occurrences found more than 1 minute late, and none when an occurrence is due within that minute, since that occurrence runs ([Misfires](scheduling.md#misfires)). Set `job.Misfire = MisfirePolicy.Skip` to keep TickerQ's behaviour for slots missed while down.
- **Changing schedules declared in code.** In TickerQ, dashboard edits to a seeded cron are replaced by the declared values when the next reconciliation epoch activates, and a cron removed from the seed list is disabled and retired, not deleted ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduling/cron-ticker)). In Cronlyn, a schedule changed at runtime is kept across restarts until its declaration changes, and a declaration deleted from code is removed at the next start of a node that registers the job ([Code, configuration and runtime](scheduling.md#code-configuration-and-runtime)).
- **Payload changes.** TickerQ warns that changing a stored payload's shape "can prevent an older job from executing" ([TickerQ docs](https://tickerq.net/docs/5.x/guides/defining-jobs)). Cronlyn payloads are serialized with System.Text.Json source generation, and a payload type that is not JSON-serializable fails the build with `CRN030` ([Payloads](jobs.md#payloads)); `job.PayloadVersion` and `job.MigratePayload` upgrade stored payloads before they run ([Payload versioning](jobs.md#payload-versioning)).
- **Delivery is at least once in both.** TickerQ advises idempotent job bodies with `context.Id` as the key ([TickerQ docs](https://tickerq.net/docs/5.x/guides/reliability)); Cronlyn advises the same with `JobContext.JobId` ([Execution and reliability](execution.md)). Cronlyn's idempotency keys stop duplicate enqueues, not duplicate runs ([Idempotency keys](execution.md#idempotency-keys)).
- **Dashboard access before you configure it.** TickerQ's dashboard uses your host authentication, or `AllowAnonymousDashboard()` as an explicit opt-in for a loopback-only demo ([TickerQ docs](https://tickerq.net/docs/5.x/dashboard)). Cronlyn's dashboard answers requests from the local machine only until `cronlyn.AddSecurity` is configured ([Authorization](dashboard.md#authorization)).
- **Licence.** Since 2026-10-13, TickerQ is distributed under the TickerQ Software License Agreement, source-available, for the commercial line 5.x and later ([TickerQ licence](https://github.com/Arcenox-co/TickerQ/blob/main/LICENSE.md)): on NuGet, from 10.5.0 for .NET 10, 9.5.0 for .NET 9 and 8.5.0 for .NET 8 ([TickerQ licensing](https://github.com/Arcenox-co/TickerQ/blob/main/LICENSING.md)). A free Community entitlement covers individuals, nonprofits, qualifying education and for-profit entities below USD 5 million in revenue; others need a Commercial Subscription, and a missing or invalid certificate blocks job execution ([TickerQ docs](https://tickerq.net/docs/5.x/getting-started/licensing)). 10.4.0 is the last version under MIT or Apache 2.0 ([NuGet](https://www.nuget.org/packages/TickerQ/10.4.0)). Cronlyn is MIT-licensed ([Cronlyn](index.md)).

## Switching over

Cronlyn has no importer from TickerQ: jobs and cron tickers stored by TickerQ stay in TickerQ's tables. Run both side by side and move one function at a time.

1. **Add Cronlyn next to TickerQ.** Install it, add `modelBuilder.ApplyCronlynConfiguration()` and generate a migration ([Getting started](getting-started.md)). Its tables go in the `cronlyn` schema, apart from TickerQ's (`ticker` by default, [TickerQ docs](https://tickerq.net/docs/5.x/entity-framework)); to choose another schema, pass it: `ApplyCronlynConfiguration("ops")`. Keep the TickerQ certificate deployed until the end: without it, TickerQ stops executing jobs ([TickerQ docs](https://tickerq.net/docs/5.x/getting-started/licensing)).
2. **Port one function.** Rewrite it as a `[CronlynJob]` class with the request type as its payload, and register it. Translate its settings: `Retries = n` becomes `attempts: n + 1`, `TimeoutSeconds` becomes `job.Timeout`, `maxConcurrency` becomes `job.MaxConcurrency` (now across all nodes).
3. **Send new work to Cronlyn.** Replace the `ITimeTickerManager.AddAsync` calls for that function with `EnqueueAsync` or `ScheduleAsync`. A `StageAsync` call becomes an `EnqueueAsync` inside the same EF Core transaction ([Enqueue in the same transaction as your data](storage-and-clustering.md#enqueue-in-the-same-transaction-as-your-data)).
4. **Recreate recurring schedules in code.** For each `SeedCronTickers` entry, add `job.RunOn(cron, timeZone)` with the time zone written out, since TickerQ's default followed the host ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduler)). In the same deployment, remove the entry from `SeedCronTickers` and advance the reconciliation epoch, as TickerQ requires when the list changes ([TickerQ docs](https://tickerq.net/docs/5.x/guides/scheduling/cron-ticker)). A new Cronlyn schedule's first occurrence is the first one strictly after it is registered ([Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule)).
5. **Move crons created at runtime.** List them with `ICronTickerManager.ListAsync` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/managers)), recreate each with `AddOrUpdateRecurringAsync` under a stable name ([Add or update](scheduling.md#add-or-update)), then pause the TickerQ one with `SetEnabledAsync(cronId, false)`. Running the script twice creates nothing new on the Cronlyn side.
6. **Let TickerQ drain.** Pending one-off jobs keep running in TickerQ. Check what is left with `ListAsync(x => x.Function == "..." && x.Status == TickerStatus.Idle)` ([TickerQ docs](https://tickerq.net/docs/5.x/guides/managers)). For jobs scheduled far ahead, schedule them again in Cronlyn with `ScheduleAsync` and a `DateTimeOffset`, then cancel them in TickerQ with `CancelAsync` or `CancelPendingAsync<TFunction>`.
7. **Remove TickerQ.** Once nothing is pending and every function is ported, remove `AddTickerQ`, `UseTickerQ`, the packages and the certificate, and drop TickerQ's tables with a migration when you no longer need their history.

## What Cronlyn does not do

- **Storage beyond its providers.** TickerQ supports MongoDB ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-lifecycle)) and, through EF Core, MariaDB, CockroachDB, YugabyteDB and Oracle Database ([TickerQ docs](https://tickerq.net/docs/5.x/entity-framework)). Cronlyn's providers are PostgreSQL, SQL Server, SQLite, MySQL, Redis and in-memory, and they are the only ones ([Storage providers](storage-and-clustering.md#storage-providers)).
- **.NET 8 and 9.** TickerQ ships a package for .NET 8, 9, 10 and 11 ([TickerQ docs](https://tickerq.net/docs/5.x/getting-started/installation)). Cronlyn runs on .NET 10 and .NET 11 ([Getting started](getting-started.md)).
- **Jobs as methods.** A `[TickerFunction]` can sit on any method ([TickerQ docs](https://tickerq.net/docs/5.x/guides/defining-jobs)). A Cronlyn job with a payload is a class of its own ([Delegate jobs](jobs.md#delegate-jobs)).
- **Other chain conditions.** TickerQ chains also run a step when the parent is cancelled (`OnCancelled`), on any terminal status, or alongside a running parent (`InProgress`), and `RetryFromAsync` restarts a settled chain from one step ([TickerQ docs](https://tickerq.net/docs/5.x/guides/job-chaining)). Cronlyn chains continue on success and compensate on dead letter ([Chaining and workflows](workflows.md)).
