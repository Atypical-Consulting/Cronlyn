# Coming from Hangfire

This page is for .NET developers who run Hangfire today and want to know what moving to Cronlyn involves: what each Hangfire concept becomes, the same code side by side, the behaviours that differ, and a plan to switch over without losing jobs. The main difference comes first. Hangfire turns a method call into a job: it serializes the method and its arguments. A Cronlyn job is a class with a stable name, and it receives one payload object, stored as JSON. Facts about Hangfire were checked on 2026-12-05 against Hangfire 1.8.25 and its documentation; each one links to its source.

## Concepts

| Hangfire | Cronlyn | Note |
| --- | --- | --- |
| `BackgroundJob.Enqueue(() => ...)`, a facade over `IBackgroundJobClient` ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/BackgroundJob.cs)) | `IJobScheduler.EnqueueAsync<TJob>(payload)` | `IJobScheduler` is injected; there is no static facade. See [Run now](scheduling.md#run-now) |
| Any public method of any class ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/passing-dependencies.html)) | A class with `[CronlynJob("name")]` that implements `IJob` or `IJob<TPayload>` | The name is the job's identity in storage. See [Jobs](jobs.md) and [Names](jobs.md#names) |
| Method arguments, serialized to JSON with Newtonsoft.Json ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/passing-arguments.html)) | One payload type, serialized with System.Text.Json source generation | A payload that is not JSON-serializable fails the build (`CRN030`). See [Payloads](jobs.md#payloads) |
| The `JobActivator` creates the class, through your IoC container if you plug one in ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/passing-dependencies.html)) | Constructor injection from a new DI scope per execution | See [Dependency injection](jobs.md#dependency-injection) |
| `BackgroundJob.Schedule(..., TimeSpan)` ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/calling-methods-with-delay.html)) | `ScheduleAsync<TJob>(payload, TimeSpan)` or a `DateTimeOffset` | See [Run later](scheduling.md#run-later) |
| `RecurringJob.AddOrUpdate("id", ..., cron)`, where the id names the recurring job ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/performing-recurrent-tasks.html)) | `job.RunOn(cron)` at registration, or `AddOrUpdateRecurringAsync(name, schedule, payload)` at runtime | Each schedule is a recurring job with its own name. See [Recurring jobs and their names](scheduling.md#recurring-jobs-and-their-names) |
| `RecurringJobOptions.TimeZone`, a `TimeZoneInfo`, UTC by default ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/RecurringJobOptions.cs)) | `timeZone:` or `RecurringSchedule.TimeZone`, an IANA id, UTC by default | See [Time zones and daylight saving time](scheduling.md#time-zones-and-daylight-saving-time) |
| `MisfireHandlingMode` `Relaxed` (default), `Strict`, `Ignorable` ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/MisfireHandlingMode.cs)) | `job.Misfire`: `RunOnce` (default), `RunAll`, `Skip` | One catch-up run (none when an occurrence is due within the threshold), one per missed occurrence, none. See [Misfires](scheduling.md#misfires) |
| `RecurringJob.Trigger("id")` and `RecurringJob.RemoveIfExists("id")` ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/performing-recurrent-tasks.html)) | `TriggerRecurringAsync(name)` and `RemoveRecurringAsync(name)` | A recurring job declared in code cannot be removed at runtime. See [Manage recurring jobs at runtime](scheduling.md#manage-recurring-jobs-at-runtime) |
| `[AutomaticRetry(Attempts = n)]`, with `OnlyOn` and `ExceptOn` ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/dealing-with-exceptions.html), [Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/AutomaticRetryAttribute.cs)) | `job.Retry = RetryPolicy.Exponential(...)`, with `DoNotRetry<TException>()` | See [Retries](execution.md#retries) |
| The `Failed` state, kept until you delete the job ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/dealing-with-exceptions.html)) | The `DeadLettered` state, kept until someone replays or deletes the job | See [Dead letter and replay](execution.md#dead-letter-and-replay) and [Retention](storage-and-clustering.md#retention) |
| `[DisableConcurrentExecution(timeoutInSeconds)]`, a distributed lock on the type and method, or on a resource built from the arguments ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/DisableConcurrentExecutionAttribute.cs)) | `job.MaxConcurrency = 1`, `job.LimitConcurrency(1, perKey: ...)`, and `job.Overlap` for recurring jobs | See [Concurrency limits](execution.md#concurrency-limits) and [Overlapping runs](scheduling.md#overlapping-runs) |
| Mutexes, semaphores and rate limiters in `Hangfire.Throttling`, part of Hangfire.Ace ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/throttling.html)) | `MaxConcurrency`, `LimitConcurrency` and `RateLimit`, in the `Cronlyn` package | See [Rate limits](execution.md#rate-limits) |
| `[Queue("alpha")]` and `BackgroundJobServerOptions.Queues` ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/configuring-queues.html)) | `job.Queue` and `cronlyn.Queues` | See [Queues and priority](execution.md#queues-and-priority) |
| `WorkerCount`, `Environment.ProcessorCount * 5` by default ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/configuring-degree-of-parallelism.html)) | `cronlyn.Node.Workers`, 5 per processor, at most 20, by default | See [Concurrency limits](execution.md#concurrency-limits) |
| `BackgroundJob.ContinueJobWith(parentId, ...)` ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/BackgroundJob.cs)) | `jobs.Chain().Then<A>(payload).Then<B>().EnqueueAsync()` | The child receives the parent's output as its payload. See [Continuations](workflows.md#continuations) |
| Batches, `BatchJob.StartNew` and `BatchJob.ContinueBatchWith`, a Hangfire Pro feature ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/using-batches.html)) | `FanOutScheduler.FanOut<T>(...).FanIn<T>()`, in the `Cronlyn` package | See [Fan-out and fan-in](workflows.md#fan-out-and-fan-in) |
| Job filters: `IClientFilter`, `IServerFilter`, `IElectStateFilter`, `IApplyStateFilter` ([Hangfire docs](https://docs.hangfire.io/en/latest/extensibility/using-job-filters.html)) | `IEnqueueFilter` before a job is stored, `IJobMiddleware` around each attempt, `IJobEventHandler` after a state change | See [Lifecycle hooks](execution.md#lifecycle-hooks) |
| Dashboard at `/hangfire`, local requests only by default, opened with an `IDashboardAuthorizationFilter` ([Hangfire docs](https://docs.hangfire.io/en/latest/configuration/using-dashboard.html)) | Dashboard at `/cronlyn`, local requests only until `cronlyn.AddSecurity` is configured, then roles and permissions | See [Dashboard authorization](dashboard.md#authorization) and [Security](security.md) |
| `UseSqlServerStorage` ([Hangfire docs](https://docs.hangfire.io/en/latest/getting-started/aspnet-core-applications.html)); Redis through `Hangfire.Pro.Redis`, on the Hangfire Pro feed ([Hangfire docs](https://docs.hangfire.io/en/latest/configuration/using-redis.html)) | `UseEntityFrameworkCore<AppDbContext>()` (PostgreSQL, SQL Server, SQLite, MySQL) or `UseRedis(...)` | Hangfire Pro and Ace are sold in paid plans ([Hangfire pricing](https://www.hangfire.io/pricing/)); every Cronlyn feature is free ([Cronlyn](index.md)). See [Storage providers](storage-and-clustering.md#storage-providers) |

## Side by side

### Set up storage, processing and the dashboard

Hangfire, from its ASP.NET Core guide ([Hangfire docs](https://docs.hangfire.io/en/latest/getting-started/aspnet-core-applications.html)):

<!-- snippet: skip Hangfire API -->
```csharp
services.AddHangfire(configuration => configuration
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(Configuration.GetConnectionString("HangfireConnection")));
services.AddHangfireServer();

app.UseHangfireDashboard();
```

Cronlyn:

```csharp
builder.Services.AddDbContextPool<AppDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("app")));
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseEntityFrameworkCore<AppDbContext>(); // jobs live in your database, through your DbContext
    cronlyn.AddSendWelcomeEmailJob();                // generated from [CronlynJob]; no assembly scanning
    cronlyn.AddDashboard();
});

var app = builder.Build();
app.MapCronlynDashboard(); // at /cronlyn
```

The Cronlyn tables live in your own DbContext, created by your next EF Core migration; a DbContext on SQL Server works the same way ([EF Core migrations](storage-and-clustering.md#ef-core-migrations)). There is no separate server registration: an app that calls `AddCronlyn` runs jobs, and one that only enqueues uses [client mode](storage-and-clustering.md#client-mode). Each job is registered by name with its generated `Add<ClassName>Job` method ([Registration](jobs.md#registration)).

### Define a job and enqueue it

Hangfire enqueues a method call on a class that its activator creates ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/passing-dependencies.html)):

<!-- snippet: skip Hangfire API -->
```csharp
public class EmailSender(IEmailService emailService)
{
    public void Send(int userId, string message) { /* ... */ }
}

BackgroundJob.Enqueue<EmailSender>(x => x.Send(13, "Hello!"));
```

Cronlyn:

```csharp
// The payload is stored as JSON, not a serialized method call: renaming a method does not break stored jobs.
JobId id = await jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(13));

public sealed record WelcomeEmailPayload(int UserId);

[CronlynJob("send-welcome-email")]
public sealed class SendWelcomeEmail(IEmailSender email) : IJob<WelcomeEmailPayload>
{
    public Task ExecuteAsync(WelcomeEmailPayload payload, JobContext context, CancellationToken cancellationToken)
        => email.SendWelcomeAsync(payload.UserId, cancellationToken);
}
```

The method's arguments become the properties of one payload record. The build checks that the payload matches the job (`CRN031`), and the job always receives a `CancellationToken` ([Run now](scheduling.md#run-now)).

### Run a job later

Hangfire ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/BackgroundJob.cs)):

<!-- snippet: skip Hangfire API -->
```csharp
BackgroundJob.Schedule<EmailSender>(x => x.Send(13, "Reminder"), TimeSpan.FromDays(1));
```

Cronlyn:

```csharp
await jobs.ScheduleAsync<SendReminder>(new ReminderPayload(13), TimeSpan.FromDays(1));
```

The job is `Scheduled` until it is due and never runs before its time ([Run later](scheduling.md#run-later)).

### A recurring job in a time zone

Hangfire ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/RecurringJob.cs)):

<!-- snippet: skip Hangfire API -->
```csharp
RecurringJob.AddOrUpdate<ReportService>(
    "nightly-report",
    x => x.BuildAsync(),
    "0 2 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Brussels") });
```

Cronlyn, declared in code, or created at runtime for one customer:

```csharp
// Declared in code: the recurring job is created or updated at startup.
cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));

// Created at runtime, one recurring job per customer, named like Hangfire's recurring job id.
RecurringJobChange change = await jobs.AddOrUpdateRecurringAsync<SyncCustomer>(
    "sync-customer-42",
    new RecurringSchedule { Cron = "0 6 * * 1-5", TimeZone = "Europe/Brussels" },
    new SyncCustomerPayload(42));
```

A schedule declared with `RunOn` is the recurring job named after the job, here `nightly-report` ([Recurring jobs and their names](scheduling.md#recurring-jobs-and-their-names)). `AddOrUpdateRecurringAsync` returns `Unchanged` when nothing changed, so calling it at every start writes nothing ([Add or update](scheduling.md#add-or-update)). Hangfire's `Cron.Daily()` returns `0 0 * * *` ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/Cron.cs)); Cronlyn takes the cron string ([Cron expressions](scheduling.md#cron-expressions)).

### Retries

Hangfire, globally and for one method ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/dealing-with-exceptions.html)):

<!-- snippet: skip Hangfire API -->
```csharp
GlobalJobFilters.Filters.Add(new AutomaticRetryAttribute { Attempts = 5 });

public class ReportService
{
    [AutomaticRetry(Attempts = 0)]
    public Task BuildAsync() { /* ... */ }
}
```

Cronlyn, per job:

```csharp
cronlyn.AddSyncInvoicesJob(job => job.Retry = RetryPolicy
    .Exponential(attempts: 5, initialDelay: TimeSpan.FromSeconds(2), jitter: 0.2)
    .DoNotRetry<ValidationException>()); // a validation error goes straight to dead letter
// attempts counts the first run: 1 means no retry, Hangfire's Attempts = 0.
cronlyn.AddNightlyReportJob(job => job.Retry = RetryPolicy.Exponential(attempts: 1, initialDelay: TimeSpan.FromSeconds(2)));
```

Cronlyn's `attempts` counts the first attempt, so `attempts: 1` means no retry, where Hangfire writes `Attempts = 0` ([Retries](execution.md#retries)).

### One run at a time

Hangfire ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/DisableConcurrentExecutionAttribute.cs)):

<!-- snippet: skip Hangfire API -->
```csharp
public class CustomerSync
{
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    public Task SyncAll() { /* ... */ }
}
```

Cronlyn:

```csharp
cronlyn.AddHourlySyncJob(job => job.MaxConcurrency = 1);                                          // one run at a time, across all nodes
cronlyn.AddSyncCustomerJob(job => job.LimitConcurrency(1, perKey: p => p.CustomerId.ToString())); // one at a time per customer
cronlyn.AddNightlyReportJob(job => job.Overlap = OverlapPolicy.BufferOne);                       // a run due mid-run waits for it to end
```

`MaxConcurrency` holds across all nodes; with a per-key limit, jobs for one customer run one after the other while other customers run alongside ([Concurrency limits](execution.md#concurrency-limits)). For a recurring job, the overlap policy decides what an occurrence does when the previous run is still going ([Overlapping runs](scheduling.md#overlapping-runs)).

### Continuations

Hangfire attaches a continuation to a job id ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/BackgroundJob.cs)):

<!-- snippet: skip Hangfire API -->
```csharp
var parentId = BackgroundJob.Enqueue<CatalogImporter>(x => x.Import("eu"));
BackgroundJob.ContinueJobWith<SearchIndexer>(parentId, x => x.Rebuild("eu"));
```

Cronlyn declares the chain in one call:

```csharp
await jobs.Chain()
    .Then<ImportCatalog>(new ImportCatalogPayload("eu"))
    .Then<RebuildSearchIndex>() // enqueued once ImportCatalog succeeds, with its result as payload
    .EnqueueAsync();
```

`ImportCatalog` implements `IJob<TPayload, TResult>`, and `RebuildSearchIndex` takes that `TResult` as its payload; the build checks that the types match ([Continuations](workflows.md#continuations)).

## What behaves differently

- **Default retry count.** Hangfire retries a failed job up to 10 times by default ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/dealing-with-exceptions.html)). Cronlyn makes 5 attempts in total, the first included ([Retries](execution.md#retries)).
- **Retry delays.** Hangfire's default delay is `(attempt - 1)^4 + 15 + random(30) * attempt` seconds ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/AutomaticRetryAttribute.cs)). Cronlyn's default starts at 2 seconds and doubles, with ±20% jitter: about 2, 4, 8 and 16 seconds ([Retries](execution.md#retries)). Review `job.Retry` for jobs that relied on Hangfire's longer waits.
- **Arguments against payloads.** Hangfire serializes the method information and its arguments, with Newtonsoft.Json, and almost any argument type works ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/calling-methods-in-background.html), [Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/passing-arguments.html)). Cronlyn stores the `[CronlynJob]` name and one payload, serialized with System.Text.Json source generation; a type such as `Stream` fails the build with `CRN030` ([Payloads](jobs.md#payloads)). Renaming a Cronlyn job name orphans the jobs stored under the old one ([Names](jobs.md#names)); a payload whose shape changes needs a [payload version](jobs.md#payload-versioning).
- **Delivery guarantee.** Hangfire's throttling guide says the only way to guarantee a job does not run twice is to make it idempotent ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/throttling.html)). Cronlyn is at least once too, and says so ([Execution and reliability](execution.md)). Keep your jobs idempotent.
- **Recovering an interrupted job.** With Redis, Hangfire re-enqueues an interrupted job after a timeout, 30 minutes by default ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/calling-methods-in-background.html)). A Cronlyn node silent for 60 seconds is marked `Dead` and its running jobs run again on another node ([Multi-node](storage-and-clustering.md#multi-node)).
- **Delayed job latency.** The Hangfire server checks the schedule every 15 seconds by default (`SchedulePollingInterval`) ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/calling-methods-with-delay.html)). Each Cronlyn node looks for due jobs every second ([Multi-node](storage-and-clustering.md#multi-node)).
- **Overlapping recurring runs.** In Hangfire you opt in with `[DisableConcurrentExecution]`, whose lock depends on an active storage connection ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/throttling.html)). A Cronlyn recurring job skips an occurrence that comes due while its previous run is still running, by default (`OverlapPolicy.Skip`); set `job.Overlap = OverlapPolicy.Allow` to keep runs overlapping ([Overlapping runs](scheduling.md#overlapping-runs)).
- **Misfires.** Both default to one catch-up run however many occurrences were missed: `Relaxed` in Hangfire ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/MisfireHandlingMode.cs)), `RunOnce` in Cronlyn. Cronlyn only calls an occurrence misfired when it is found more than 1 minute late (`cronlyn.MisfireThreshold`), and `RunOnce` creates no catch-up when an occurrence is due within that minute, since that occurrence runs ([Misfires](scheduling.md#misfires)).
- **Time zones.** Hangfire takes a `TimeZoneInfo` ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/RecurringJobOptions.cs)); Cronlyn takes an IANA id as a string, such as `Europe/Brussels`. Both run in UTC without one. Cronlyn's handling of the days the clock changes is in [Time zones and daylight saving time](scheduling.md#time-zones-and-daylight-saving-time).
- **Queue order.** With Hangfire.SqlServer, queues are processed in alphanumeric order and the order of `Queues` is ignored ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/configuring-queues.html)). In Cronlyn the order of `cronlyn.Queues` is the priority, on every storage ([Queues and priority](execution.md#queues-and-priority)).
- **Workers.** Hangfire's default is `Environment.ProcessorCount * 5` ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/configuring-degree-of-parallelism.html)). Cronlyn's is 5 per processor, capped at 20 per node ([Concurrency limits](execution.md#concurrency-limits)). A 16-core machine runs 80 Hangfire workers and 20 Cronlyn workers by default.
- **Cancellation and shutdown.** A Hangfire job asks for a token by taking a `CancellationToken` parameter, enqueued as a placeholder such as `CancellationToken.None`; on shutdown the job goes back to the start of its queue ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/using-cancellation-tokens.html)). Every Cronlyn job receives the token in `ExecuteAsync`, and it also fires on a [timeout](execution.md#timeouts). On shutdown, a job still running after `HostOptions.ShutdownTimeout` is released to another node, and the release does not count as a retry ([Graceful shutdown](execution.md#graceful-shutdown)).

## Switching over

Cronlyn has no importer from Hangfire ([Out of scope](index.md#out-of-scope)): jobs and recurring schedules are not copied from Hangfire's storage. Run both side by side and move one job type at a time.

1. **Add Cronlyn next to Hangfire.** Install the packages, add `ApplyCronlynConfiguration` to your DbContext and apply the migration ([Getting started](getting-started.md)). Hangfire keeps its own tables and keeps processing its jobs.
2. **Write one Cronlyn job per Hangfire job method.** Turn the method's arguments into a payload record, and pick a name you will keep ([Names](jobs.md#names)). The class's constructor dependencies stay as they are: Cronlyn injects them from a new scope per execution ([Dependency injection](jobs.md#dependency-injection)).
3. **Switch the call sites of that job type.** Replace `BackgroundJob.Enqueue` and `Schedule` with `jobs.EnqueueAsync` and `jobs.ScheduleAsync`. With the EF Core provider, an enqueue can join your own transaction ([Enqueue in the same transaction as your data](storage-and-clustering.md#enqueue-in-the-same-transaction-as-your-data)). Set the retry policy, queue and limits the Hangfire attributes gave it.
4. **Recreate each recurring job in code.** Declare it with `RunOn`, or create it with `AddOrUpdateRecurringAsync` for per-customer schedules, and remove the Hangfire one with `RecurringJob.RemoveIfExists` in the same deploy, so no occurrence runs in both. A new Cronlyn recurring job's first occurrence is the first one strictly after it is registered ([Run on a recurring schedule](scheduling.md#run-on-a-recurring-schedule)): deploy between two occurrences, or trigger one by hand with `TriggerRecurringAsync`.
5. **Let Hangfire drain.** Once no code enqueues a job type in Hangfire, its waiting and scheduled jobs still run there. Wait until they have run, or re-create the far-off scheduled ones in Cronlyn and delete them in Hangfire. Retry or delete the jobs left in Hangfire's `Failed` state.
6. **Remove Hangfire.** When no job is left in Hangfire, remove `AddHangfire`, `AddHangfireServer`, the dashboard and the packages, then its tables.

Before the first deploy, configure `cronlyn.AddSecurity` for the dashboard ([Security](security.md)) and go through the [Production checklist](production.md).

## What Cronlyn does not do

- **Any method as a job.** Hangfire runs a call to any public method ([Hangfire docs](https://docs.hangfire.io/en/latest/background-methods/passing-dependencies.html)). A Cronlyn job is a `[CronlynJob]` class, or a lambda registered at startup that takes no payload ([Delegate jobs](jobs.md#delegate-jobs)).
- **A continuation on a job enqueued earlier.** Hangfire's `ContinueJobWith` takes the id of an existing job ([Hangfire source](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/BackgroundJob.cs)). A Cronlyn chain is declared with `jobs.Chain()` before its first job is stored, and no call attaches a continuation to an existing job id. Enqueue the follow-up from the first job, or from an event handler on `Succeeded` ([Continuations](workflows.md#continuations)).
- **An application-wide retry policy.** Hangfire sets one with `GlobalJobFilters` ([Hangfire docs](https://docs.hangfire.io/en/latest/background-processing/dealing-with-exceptions.html)). Cronlyn sets `job.Retry` per job, with a fixed default; share one `RetryPolicy` value across your registrations ([Retries](execution.md#retries)).
- **Community storages.** Hangfire lists third-party storages such as Hangfire.PostgreSql and Hangfire.Mongo ([Hangfire extensions](https://www.hangfire.io/extensions.html)). Cronlyn's storage layer is internal: its providers are the only ones, and MongoDB is not among them ([Storage providers](storage-and-clustering.md#storage-providers)).
- **.NET Framework.** Hangfire.Core 1.8.25 targets .NET Framework 4.5.1 and 4.6, and .NET Standard 1.3 and 2.0 ([NuGet](https://www.nuget.org/packages/Hangfire.Core/1.8.25)). Cronlyn targets .NET 10 and .NET 11 only ([Technical decisions](index.md#technical-decisions)).
