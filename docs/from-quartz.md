# Coming from Quartz.NET

This page is for .NET developers who run Quartz.NET today and are weighing a move to Cronlyn, or making it. It maps each Quartz concept to its Cronlyn counterpart, shows the same tasks side by side, lists the differences that catch people out, and gives a plan to switch over without losing jobs. Facts about Quartz.NET were checked on 2026-12-05 against Quartz.NET 4.9.2 ([NuGet](https://www.nuget.org/packages/Quartz/4.9.2)) and its documentation; each one links to its source.

## Concepts

| Quartz.NET | Cronlyn | Note |
| --- | --- | --- |
| `IJob` with `ValueTask Execute(IJobExecutionContext, CancellationToken)` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/jobs-and-triggers.html)) | A class with `[CronlynJob("name")]` that implements `IJob` or `IJob<TPayload>` ([Jobs](jobs.md)) | Both build the job from DI in a scope per execution ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-jobs.html), [Dependency injection](jobs.md#dependency-injection)) |
| `JobDataMap`, filled with `UsingJobData`, read from `context.MergedJobDataMap` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-jobs.html)) | A typed payload record ([Payloads](jobs.md#payloads)) | A payload that does not match the job's type fails the build with `CRN031` ([Run now](scheduling.md#run-now)) |
| `JobKey` and `TriggerKey`: a name plus a group, `DEFAULT` when none is given ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/jobs-and-triggers.html)) | The job name in `[CronlynJob]`, and one name per recurring job ([Names](jobs.md#names), [Recurring jobs and their names](scheduling.md#recurring-jobs-and-their-names)) | No groups. To find or act on related jobs, use [tags](jobs.md#tags) and [queues](execution.md#queues-and-priority) |
| `JobBuilder`, `AddJob`, `StoreDurably()` to keep a job with no trigger ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/one-off-job.html)) | The generated `Add<ClassName>Job()` method ([Registration](jobs.md#registration)) | A registered job can be enqueued at any time; there is no durable flag |
| Simple trigger (`WithSimpleSchedule`), or a trigger with only `StartAt` that fires once ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/one-off-job.html)) | `ScheduleAsync` for one run, `RecurringSchedule.Interval` for a repeat ([Run later](scheduling.md#run-later), [Fixed intervals](scheduling.md#fixed-intervals)) | |
| Cron trigger (`WithCronSchedule`) ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/crontriggers.html)) | `job.RunOn(cron, timeZone)` ([Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule)) | The cron dialects differ; see [What behaves differently](#what-behaves-differently) |
| Calendar interval trigger: "every day keeps the wall-clock hour across a daylight saving change" ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/jobs-and-triggers.html)) | An `Interval` of whole days, which keeps the local time ([Fixed intervals](scheduling.md#fixed-intervals)) | |
| Several triggers per job, each with its own `JobDataMap` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/multiple-triggers.html)) | Several recurring jobs per job, each with its own payload ([Recurring jobs and their names](scheduling.md#recurring-jobs-and-their-names)) | |
| Misfire instructions: `FireAndProceed`, `DoNothing`, `IgnoreMisfires` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/crontriggers.html)) | `MisfirePolicy.RunOnce`, `Skip`, `RunAll` ([Misfires](scheduling.md#misfires)) | Set on the job, for all its recurring jobs |
| `OverlapPolicy` on a trigger: `Default`, `Skip`, `BufferOne`, `CancelPrevious`, `AllowAll` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/overlap-policy.html)) | `OverlapPolicy` on the job: `Skip`, `Allow`, `BufferOne`, `CancelPrevious` ([Overlapping runs](scheduling.md#overlapping-runs)) | Applied per recurring job, as Quartz applies it per trigger. The defaults differ |
| `[DisallowConcurrentExecution]`: no two executions of the same JobDetail at once ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-jobs.html)) | `job.MaxConcurrency = 1`, or `LimitConcurrency(1, perKey: ...)` per customer ([Concurrency limits](execution.md#concurrency-limits)) | Quartz's holds across a clustered store; Cronlyn's across all nodes |
| `[PersistJobDataAfterExecution]`: the stored `JobDataMap` is updated after each run ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-jobs.html)) | No counterpart | See [What Cronlyn does not do](#what-cronlyn-does-not-do) |
| `ICalendar`, `HolidayCalendar`, `AddCalendar`, `WithCalendarName` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-triggers.html)) | `cronlyn.AddCalendar`, `SkipOn`, `PostponeOn`, holiday providers ([Holidays and calendars](scheduling.md#holidays-and-calendars)) | Cronlyn can postpone a blocked run instead of skipping it |
| `RetryPolicy` on a trigger, `[RetryPolicy]` on a job class, `UseDefaultRetryPolicy` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/retrying-failed-jobs.html)) | `job.Retry = RetryPolicy.Exponential(...)` ([Retries](execution.md#retries)) | The defaults and the counting differ |
| `RAMJobStore` (the default) and AdoJobStore through `UsePersistentStore` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/job-stores.html)) | `UseInMemory()`, `UseEntityFrameworkCore<TContext>()`, `UseRedis(...)` ([Storage providers](storage-and-clustering.md#storage-providers)) | Cronlyn's tables come from an EF Core migration ([EF Core migrations](storage-and-clustering.md#ef-core-migrations)) |
| Clustering: `UseClustering()`, the same `InstanceName` and a different `InstanceId` on each node ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/advanced-enterprise-features.html)) | Several nodes on the same storage ([Multi-node](storage-and-clustering.md#multi-node)) | Each node needs its own `Node.Name` |
| `AddQuartz` and `AddQuartzHostedService` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/hosted-services-integration.html)) | `AddCronlyn`, or `AddCronlynClient` for an app that only enqueues ([Getting started](getting-started.md), [Client mode](storage-and-clustering.md#client-mode)) | |
| `IJobListener`, `ITriggerListener`, which can veto a firing ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/trigger-and-job-listeners.html)) | `IJobMiddleware` around each attempt, `IJobEventHandler` after a state change, `IEnqueueFilter` before a job is stored ([Lifecycle hooks](execution.md#lifecycle-hooks)) | A middleware that does not call `next` skips the run |
| `scheduler.TriggerJob(jobKey)` fires a stored job once, now ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/one-off-job.html)) | `EnqueueAsync`, or `TriggerRecurringAsync` for a recurring job ([Run now](scheduling.md#run-now), [Pause, resume, trigger](scheduling.md#pause-resume-trigger)) | |
| `Quartz.Dashboard`, mapped with `MapQuartzDashboard()` at `/quartz` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/dashboard.html)) | `Cronlyn.Dashboard`, mapped with `MapCronlynDashboard()` at `/cronlyn` ([Dashboard](dashboard.md)) | |

## Side by side

### Define a job

Quartz reads its input from the `JobDataMap` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/multiple-triggers.html)):

<!-- snippet: skip Quartz.NET API -->
```csharp
public class SendWelcomeEmailJob(IEmailSender email) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        int userId = context.MergedJobDataMap.GetInt("UserId");
        await email.SendWelcomeAsync(userId, cancellationToken);
    }
}
```

```csharp
// A typed payload replaces the JobDataMap: the build checks it, no string keys to read back.
public sealed record WelcomeEmailPayload(int UserId);

[CronlynJob("send-welcome-email")]
public sealed class SendWelcomeEmail(IEmailSender email) : IJob<WelcomeEmailPayload>
{
    public Task ExecuteAsync(WelcomeEmailPayload payload, JobContext context, CancellationToken cancellationToken)
        => email.SendWelcomeAsync(payload.UserId, cancellationToken);
}
```

The `JobDataMap` keys become the properties of a payload record. Register the job with the generated `cronlyn.AddSendWelcomeEmailJob()`; nothing is discovered by reflection ([Registration](jobs.md#registration)).

### Run a job now or later

Quartz fires a durable job with `TriggerJob`, or schedules a job with a one-shot trigger ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/one-off-job.html)):

<!-- snippet: skip Quartz.NET API -->
```csharp
JobDataMap data = new() { { "UserId", 42 } };
await scheduler.TriggerJob(new JobKey("send-welcome-email"), data, cancellationToken);

IJobDetail job = JobBuilder.Create<SendReminderJob>().WithIdentity("reminder-42").Build();
ITrigger trigger = TriggerBuilder.Create()
    .WithIdentity("reminder-42")
    .StartAt(DateTimeOffset.UtcNow.AddHours(2))
    .Build();
await scheduler.ScheduleJob(job, trigger, cancellationToken: cancellationToken);
```

```csharp
await jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(42));                // now
await jobs.ScheduleAsync<SendReminder>(new ReminderPayload(42), TimeSpan.FromHours(2)); // in 2 hours, no trigger to build
```

Each call stores one execution with its own payload ([Run now](scheduling.md#run-now), [Run later](scheduling.md#run-later)). There is no trigger to name or clean up.

### A recurring job in a time zone

<!-- snippet: skip Quartz.NET API -->
```csharp
builder.Services.AddQuartz(q =>
{
    q.ScheduleJob<NightlyReportJob>(trigger => trigger
        .WithIdentity("nightly-report")
        .WithCronSchedule("0 0 2 * * ?", x => x
            .InTimeZone(TimeZones.FindById("Europe/Brussels"))));
});
```

```csharp
// 5 fields, no seconds and no "?": Quartz's "0 0 2 * * ?" becomes "0 2 * * *".
cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
```

The Quartz expression has a seconds field first and a `?` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/cron-expressions.html)). The Cronlyn one has 5 fields, or 6 with seconds first, and its time zone is an IANA id ([Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule)).

### One job, several schedules

Quartz gives one job several triggers, each with its own data ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/multiple-triggers.html)):

<!-- snippet: skip Quartz.NET API -->
```csharp
q.AddJob<CustomerProcessJob>(j => j.WithIdentity(CustomerProcessJob.Key).StoreDurably());

q.AddTrigger<CustomerProcessJob>(t => t
    .ForJob(CustomerProcessJob.Key)
    .WithIdentity("customer-1-nightly")
    .UsingJobData("CustomerId", "1")
    .WithCronSchedule("0 0 2 ? * *", x => x.InTimeZone(TimeZones.FindById("Europe/Brussels"))));

q.AddTrigger<CustomerProcessJob>(t => t
    .ForJob(CustomerProcessJob.Key)
    .WithIdentity("customer-2-us")
    .UsingJobData("CustomerId", "2")
    .WithCronSchedule("0 0 8 ? * *", x => x.InTimeZone(TimeZones.FindById("America/New_York"))));
```

```csharp
cronlyn.AddSyncCustomerJob(job => job
    .RunOn("0 2 * * *", "Europe/Brussels", new SyncCustomerPayload(1)) // recurring job "sync-customer"
    .RunOn(new RecurringSchedule { Cron = "0 8 * * *", TimeZone = "America/New_York" }, "sync-customer-us", new SyncCustomerPayload(2)));
```

The first schedule is the recurring job named after the job (`sync-customer`); the second is named `sync-customer-us`. Recurring job names are unique across all jobs ([Recurring jobs and their names](scheduling.md#recurring-jobs-and-their-names)). Schedules created at runtime, one per customer for example, use `AddOrUpdateRecurringAsync` ([Add or update](scheduling.md#add-or-update)).

### Retries

<!-- snippet: skip Quartz.NET API -->
```csharp
q.AddTrigger<ImportJob>(t => t
    .ForJob("import", "nightly")
    .WithCronSchedule("0 0 2 * * ?")
    .WithRetryPolicy(RetryPolicy.Exponential(
        maxAttempts: 4,
        initialDelay: TimeSpan.FromSeconds(2),
        factor: 2,
        maxDelay: TimeSpan.FromMinutes(10),
        jitter: 0.2)));
```

```csharp
cronlyn.AddSyncInvoicesJob(job => job.Retry = RetryPolicy
    .Exponential(attempts: 5, initialDelay: TimeSpan.FromSeconds(2), jitter: 0.2) // 5 runs in all, the first included
    .DoNotRetry<ValidationException>());                                         // dead-lettered at once, never retried
```

Both run a job that keeps failing 5 times: Quartz's `maxAttempts` counts the retries after the first failure ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/retrying-failed-jobs.html)), Cronlyn's `attempts` counts every attempt, the first included ([Retries](execution.md#retries)). In Cronlyn the policy belongs to the job, and `DoNotRetry` sends an exception straight to `DeadLettered`.

### No overlapping runs

<!-- snippet: skip Quartz.NET API -->
```csharp
[DisallowConcurrentExecution]
public class HourlySyncJob : IJob
{
    public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default) => default;
}

q.AddTrigger(t => t
    .ForJob("report")
    .WithCronSchedule("0 0/5 * * * ?")
    .WithOverlapPolicy(OverlapPolicy.BufferOne));
```

```csharp
cronlyn.AddHourlySyncJob(job => job.MaxConcurrency = 1);                                          // [DisallowConcurrentExecution], across all nodes
cronlyn.AddSyncCustomerJob(job => job.LimitConcurrency(1, perKey: p => p.CustomerId.ToString())); // one at a time per customer
cronlyn.AddNightlyReportJob(job => job.Overlap = OverlapPolicy.BufferOne);                       // a run due mid-run waits for it to end
```

`MaxConcurrency = 1` keeps the whole job to one run at a time across nodes, like `[DisallowConcurrentExecution]` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-jobs.html)); a per-key limit replaces one JobDetail per customer ([Concurrency limits](execution.md#concurrency-limits)). The overlap policy acts per recurring job ([Overlapping runs](scheduling.md#overlapping-runs)).

### Persistent storage and several nodes

<!-- snippet: skip Quartz.NET API -->
```csharp
builder.Services.AddQuartz(q =>
{
    q.ConfigureScheduler(options => options.InstanceName = "orders");
    q.UsePersistentStore(store =>
    {
        store.UsePostgres(connectionString);
        store.UseClustering();
    });
});
builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);
```

```csharp
builder.Services.AddDbContextPool<AppDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("app")));

builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseEntityFrameworkCore<AppDbContext>(); // every node on this database shares the work: no clustering switch
    cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
    cronlyn.AddDashboard();
});
```

Quartz needs its `QRTZ_` tables, created by its scripts or `ProvisionSchema()`, and `UseClustering()` for several nodes ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/job-stores.html), [clustering](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/advanced-enterprise-features.html)). Cronlyn's tables live in your DbContext, through a migration, and every node on PostgreSQL, SQL Server, MySQL or Redis shares the work with no switch to turn on ([EF Core migrations](storage-and-clustering.md#ef-core-migrations), [Multi-node](storage-and-clustering.md#multi-node)).

## What behaves differently

- **Retries are on by default.** In Quartz, a failed job with no retry policy at any level is reported, not retried ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/retrying-failed-jobs.html)). A Cronlyn job without `job.Retry` gets 5 attempts, exponential from 2 seconds, and every exception is retried ([Retries](execution.md#retries)). A job that must not run twice, such as a charge, needs an explicit policy in Cronlyn.
- **Attempts are counted differently.** Quartz's `Fixed(3, ...)` runs a failing job 4 times; Cronlyn's `attempts: 3` runs it 3 times (same sources as above).
- **The default time zone.** A Quartz trigger that names no zone reads its schedule in `TimeZoneInfo.Local`, unless the scheduler has a `DefaultTimeZone` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-triggers.html)). A Cronlyn schedule without a time zone runs in UTC ([Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule)). Name the zone on every schedule you move.
- **Cron fields.** A Quartz expression has 6 or 7 fields: seconds first and an optional year, with `?` in a day field ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/cron-expressions.html)). Cronlyn takes 5 fields, or 6 with seconds first; it accepts `?` in a day field, read as `*`, and day and month names, but has no year field ([Cron expressions](scheduling.md#cron-expressions)). `0 0 2 * * ?` becomes `0 2 * * *`.
- **Day-of-week numbers shift by one.** Quartz numbers the days 1 to 7 from Sunday, so `5` is Thursday ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/cron-expressions.html)). In Cronlyn, as in standard cron, `1-5` is Monday to Friday ([Natural-language schedules](scheduling.md#natural-language-schedules)). Quartz `0 0 9 ? * 2-6` is Cronlyn `0 9 * * 1-5`.
- **Overlap default.** A Quartz trigger's `Default` policy starts a due firing beside the running one ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/overlap-policy.html)). Cronlyn's default is `Skip`: the occurrence is recorded as `Skipped` ([Overlapping runs](scheduling.md#overlapping-runs)). Set `OverlapPolicy.Allow` where runs are meant to overlap.
- **First run of a new schedule.** Quartz's `StartNow()` fires a trigger at once ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/jobs-and-triggers.html)). A new Cronlyn recurring job's first occurrence is the first one strictly after it is registered, and an interval without `StartAt` first runs one interval later ([Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule), [Fixed intervals](scheduling.md#fixed-intervals)). Use `TriggerRecurringAsync` for a run now.
- **Misfires.** Quartz counts a firing as misfired when the scheduler was down or no thread was free, with a threshold of one minute on a persistent store and five seconds in memory, which a trigger can override; a cron trigger's default fires once and proceeds ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-triggers.html)). Cronlyn counts an occurrence as misfired when no node was up, with one threshold for the whole application (1 minute by default); its default, `RunOnce`, also creates one catch-up run, or none when an occurrence is due within the threshold, since that occurrence runs ([Misfires](scheduling.md#misfires)).
- **A node that dies.** Quartz failover recovers a dead node's executions only for jobs that call `RequestRecovery()` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/advanced-enterprise-features.html)). Cronlyn always releases the jobs of a node silent for 60 seconds (by default), and another node runs them again: delivery is at least once, so make jobs idempotent ([Multi-node](storage-and-clustering.md#multi-node), [Execution and reliability](execution.md)).
- **Shutdown.** `AddQuartzHostedService` does not wait for running jobs by default (`WaitForJobsToComplete` is `false`) ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/hosted-services-integration.html)). A Cronlyn node gives running jobs the host's `HostOptions.ShutdownTimeout`, then signals their `CancellationToken` and releases them to another node ([Graceful shutdown](execution.md#graceful-shutdown)).
- **Job data.** A Quartz `JobDataMap` is serialized by the store and merged from the job and the trigger, the trigger winning on a shared key ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/multiple-triggers.html)). A Cronlyn payload is the whole input of one execution, serialized to JSON with source generation; a type that cannot be serialized fails the build, and stored payloads are upgraded with `PayloadVersion` and `MigratePayload` ([Payloads](jobs.md#payloads), [Payload versioning](jobs.md#payload-versioning)).
- **Scheduling in your own transaction.** Quartz joins your transaction only with `AcceptEnlistedTransactions` and `scheduler.EnlistTransaction(...)` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/job-stores.html)). With the EF Core provider, `IJobScheduler` from the same DI scope as your DbContext joins its current transaction on its own ([Enqueue in the same transaction as your data](storage-and-clustering.md#enqueue-in-the-same-transaction-as-your-data)).
- **Dashboard access.** `MapQuartzDashboard()` with no authorization statement fails the start ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/dashboard.html)). The Cronlyn dashboard answers local requests only until `cronlyn.AddSecurity` is configured ([Authorization](dashboard.md#authorization)).
- **Same type names.** Both libraries have types named `IJob`, `IJob<T>`, `RetryPolicy` and `OverlapPolicy` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/one-off-job.html), [retries](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/retrying-failed-jobs.html), [overlap](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/overlap-policy.html); [Jobs](jobs.md), [Retries](execution.md#retries), [Overlapping runs](scheduling.md#overlapping-runs)). While both are installed, keep Quartz jobs and Cronlyn jobs in separate files, or use a `using` alias, to avoid ambiguous references.

## Switching over

Cronlyn has no importer from Quartz.NET: it does not read the jobs, triggers or calendars in the `QRTZ_` tables. Move one job type at a time, with both schedulers running in the same app.

1. **Add Cronlyn next to Quartz.** Install the packages, add `ApplyCronlynConfiguration()` to your DbContext and run the migration ([Getting started](getting-started.md)). Cronlyn's tables sit in the `cronlyn` schema (with the `cronlyn_` prefix on SQLite and MySQL), so the `QRTZ_` tables are left alone ([EF Core migrations](storage-and-clustering.md#ef-core-migrations)).
2. **Port one job type.** Rewrite it as a `[CronlynJob]` class, turn its `JobDataMap` keys into a payload record, and register it. Set `job.Retry`, `job.Overlap`, `job.Misfire` and `job.MaxConcurrency` to the behaviour you had in Quartz, since the defaults differ (see above).
3. **Recreate its schedules in code.** Each trigger becomes a `RunOn(...)` with an explicit time zone, or an entry read by `AddRecurringJobs` from configuration ([Recurring jobs from configuration](scheduling.md#recurring-jobs-from-configuration)). Triggers your app created at runtime become `AddOrUpdateRecurringAsync` calls ([Add or update](scheduling.md#add-or-update)). Rewrite each cron expression: drop a seconds field of `0` (or keep 6 fields), keep `?` or replace it with `*`, and write the days of the week as names (`MON-FRI`), which both accept, or lower each Quartz day number by one ([Cron expressions](scheduling.md#cron-expressions)). Each Quartz calendar becomes a `cronlyn.AddCalendar` ([Holidays and calendars](scheduling.md#holidays-and-calendars)).
4. **Check the next occurrences.** The dashboard and `GetNextOccurrencesAsync` list them in the schedule's local time, calendars applied ([Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule)). Compare them with the Quartz trigger's before you switch.
5. **Switch the schedule.** Remove the Quartz trigger (`scheduler.UnscheduleJob(triggerKey)` ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/one-off-job.html))) in the same deployment that adds the Cronlyn schedule. An occurrence that fell between the two can be run with `BackfillAsync` ([Backfill a past range](scheduling.md#backfill-a-past-range)).
6. **Switch the one-off calls.** Replace `TriggerJob` and one-shot `ScheduleJob` calls with `EnqueueAsync` and `ScheduleAsync`. Keep Quartz running until the one-shot triggers it already holds have fired: that is its queue draining.
7. **Remove Quartz.** Once no Quartz trigger is left, remove `AddQuartz`, `AddQuartzHostedService` and the packages, then drop the `QRTZ_` tables.

## What Cronlyn does not do

- **No data written back by a run.** Quartz's `[PersistJobDataAfterExecution]` stores the `JobDataMap` a run changed for the next run ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-jobs.html)). Cronlyn has no way for a run to change the payload the next run receives; keep that state in your own tables. A run can report what it did in its [run report](jobs.md#run-report).
- **No groups.** Quartz keys carry a group ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/jobs-and-triggers.html)). Cronlyn identifies jobs and recurring jobs by name, and groups work with [tags](jobs.md#tags) and [queues](execution.md#queues-and-priority).
- **No other trigger types.** Quartz also has RFC 5545 recurrence triggers and daily time-interval triggers ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/jobs-and-triggers.html)). A Cronlyn schedule is a cron expression or a fixed interval ([The `RecurringSchedule` record](scheduling.md#the-recurringschedule-record)).
- **No per-trigger priority or misfire threshold.** Quartz triggers carry a priority and can set their own misfire threshold ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-triggers.html)). Cronlyn orders work by [queue](execution.md#queues-and-priority) and has one misfire threshold for the application ([Misfires](scheduling.md#misfires)).
- **Fewer databases.** AdoJobStore also targets Oracle and Firebird, plus a generic SQL dialect ([Quartz docs](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/job-stores.html)). Cronlyn stores jobs in PostgreSQL, SQL Server, SQLite, MySQL, Redis or memory ([Storage providers](storage-and-clustering.md#storage-providers)).
