# Scheduling

A job runs in one of four ways: now, later, on a recurring schedule, or on demand. All of them go through `IJobScheduler`, which you inject wherever you need it.

## Run now

```csharp
JobId id = await jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(42));
```

The job is stored and runs as soon as a worker is free. `EnqueueAsync` accepts `EnqueueOptions` for an [idempotency key](execution.md#idempotency-keys), a [queue](execution.md#queues-and-priority), a [time-to-live](execution.md#time-to-live) or a [calendar](#calendars-for-one-off-jobs).

The payload parameter is an `object`, because C# cannot infer the payload type from `TJob`. The build still checks it: a payload that does not match the job's payload type fails with `CRN031`, and Cronlyn checks it again at runtime.

## Run later

```csharp
await jobs.ScheduleAsync<SendReminder>(payload, TimeSpan.FromHours(2));
await jobs.ScheduleAsync<SendReminder>(payload, new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.FromHours(1)));
await jobs.ScheduleAsync<HourlySync>(TimeSpan.FromHours(2)); // a job that takes no payload
```

The job's state is `Scheduled` until it is due. It never runs before its time.

## Run many at once

```csharp
IReadOnlyList<JobId> ids = await jobs.EnqueueManyAsync(
[
    JobRequest.Create<ChargeOrder>(new ChargeOrderPayload(981), new EnqueueOptions { IdempotencyKey = "order-981" }),
    JobRequest.Create<ChargeOrder>(new ChargeOrderPayload(982), new EnqueueOptions { IdempotencyKey = "order-982" }),
    JobRequest.Create<GenerateReport>(new ReportRequest("eu"), runAt: new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero)),
    JobRequest.Create<HourlySync>(), // a job that takes no payload
]);
```

`EnqueueManyAsync` stores 1 to 1000 jobs in one transaction: every job is stored, or none is. `ids[i]` is the id of the i-th request. Each request is checked as `EnqueueAsync` checks it (registered job, payload, options, calendars) before anything is stored; one invalid request refuses the whole batch with `CRN-INVALID-REQUEST` (or the request's own code), and the message starts with its index, `jobs[2]:`. A request whose [idempotency key](execution.md#idempotency-keys) is already stored answers the existing job's id, so retrying a whole batch is safe. `JobRequest.Create<TJob>` serializes the payload when the batch is enqueued and is checked by `CRN031` at compile time; until then its `JobName` holds the class name, because only the host knows the registered name. `new JobRequest("import-order", payload)` names a job type and takes its payload as JSON, like `EnqueueAsync(string, JsonElement?)`. Over the [HTTP API](api.md#batch-enqueue), the same call is `POST /v1/jobs/batch`, and a [remote client](api.md#remote-client) sends the batch in one request.

## Run on a recurring schedule

Declare the schedule when you register the job:

```csharp
cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
cronlyn.AddHeartbeatJob(job => job.RunOn("*/30 * * * * *"));
```

- Cron expressions take 5 fields, or 6 with seconds first. `*/30 * * * * *` runs every 30 seconds.
- The time zone is an IANA id. Without one, the schedule runs in UTC.
- A job that takes a payload passes it too: `job.RunOn("0 * * * *", payload: new SyncPayload("eu"))`.
- A new recurring job's first occurrence is the first one strictly after it is registered.
- Each occurrence creates exactly one execution, even when several nodes run the scheduler.
- The dashboard and `IJobScheduler.GetNextOccurrencesAsync` list the next occurrences in the schedule's local time, with the [calendars](#holidays-and-calendars) applied: a skipped occurrence is left out, a postponed one appears at its new time.

An invalid expression in code fails the build: `CRN010: Invalid cron expression, hour must be 0-23`.

### Recurring jobs and their names

Each schedule is a **recurring job**, with its own name. The schedule declared with `RunOn(cron)` is the recurring job named after the job (`nightly-report` above). A job can have several, each with its own payload and schedule:

```csharp
cronlyn.AddSyncCustomerJob(job => job
    .RunOn("0 2 * * *", "Europe/Brussels", new SyncCustomerPayload(1))
    .RunOn(new RecurringSchedule { Cron = "0 8 * * *", TimeZone = "America/New_York" }, "sync-customer-us", new SyncCustomerPayload(2)));
```

A name has 1 to 200 characters: letters, digits and `.`, `_`, `:`, `@`, `-`, starting with a letter or a digit, so it is safe in a URL. It is unique across all jobs: two declarations with the same name fail the start of the application, naming it. Recurring jobs can also come from [configuration](#recurring-jobs-from-configuration) or be [created at runtime](#manage-recurring-jobs-at-runtime), one per customer for example.

### The `RecurringSchedule` record

`RunOn("0 2 * * *")` is the short form of `RunOn(new RecurringSchedule { Cron = "0 2 * * *" })`. The record describes when a recurring job runs and nothing else (the [overlap](#overlapping-runs) and [misfire](#misfires) policies belong to the job), and the same names are used in C#, in the MCP and HTTP JSON and in [configuration](#recurring-jobs-from-configuration):

| Property | Meaning |
| --- | --- |
| `Cron` | A cron expression; see [Cron expressions](#cron-expressions) |
| `Interval` | A fixed interval instead of a cron; see [Fixed intervals](#fixed-intervals) |
| `AfterCompletion` | With `Interval`: measured from the end of the previous run |
| `TimeZone` | An IANA id; UTC when null |
| `StartAt`, `EndAt` | No occurrence before `StartAt` or after `EndAt` (both included) |
| `MaxOccurrences` | The recurring job ends after this many occurrences |
| `SkipOn`, `PostponeOn` | A [calendar](#holidays-and-calendars) whose blocked times are skipped, or postponed to the next allowed instant |

Exactly one of `Cron` and `Interval` is set. An invalid schedule (both or neither, `AfterCompletion` without `Interval`, an interval under 1 second, `EndAt` before `StartAt`, `MaxOccurrences` under 1, an unknown calendar) is refused with `CRN-SCHED-INVALID`, whose message names the property, and nothing is stored.

### Cron expressions

Besides `*`, lists, ranges and steps, Cronlyn reads these extras:

| Extra | Field | Example | Runs |
| --- | --- | --- | --- |
| `L` | day of month | `0 18 L * *` | The last day of every month at 18:00 |
| `LW` | day of month | `0 9 LW * *` | The last weekday of every month at 09:00 |
| `nW` | day of month | `0 9 15W * *` | The weekday nearest the 15th |
| `nL` | day of week | `0 17 * * 5L` | The last Friday of every month at 17:00 |
| `n#k` | day of week | `0 8 * * 1#2` | The second Monday of every month at 08:00 |
| `H` | any | `H H(0-5) * * *` | Once a day, at a minute and an hour between 00:00 and 05:59 picked for each recurring job |

`?` is read as `*` in the day of month and day of week fields, so a Quartz-style `0 9 ? * MON-FRI` works as written. Day of week and month names are accepted too: `MON` to `SUN`, `JAN` to `DEC`, in lists and ranges (`0 6 1 JAN,JUL ?` runs at 06:00 on 1 January and 1 July).

`H` spreads recurring jobs that share a schedule, so 1000 per-customer syncs do not all start at 02:00. Its value comes from a stable hash of the recurring job name and the field's position: it is the same on every node, after every restart and in every version. `H` takes the whole range of its field (1 to 28 in day of month), `H(a-b)` a range, and `H/n` or `H(a-b)/n` a step with a picked offset: `H/15` in minutes runs every 15 minutes, at the same offset each hour. The previews show the actual times.

#### Validate and preview a cron expression

An app that lets people type a cron expression can check it, and show its next occurrences, with `CronlynCron`: static, synchronous, with no host, no DI scope and no storage, and with the grammar and the time-zone rules the scheduler runs.

```csharp
if (!CronlynCron.TryParse("0 6 * * 1-5", "Europe/Brussels", out var error))
{
    // "Invalid cron expression '0 25 * * *': ..." or "Unknown time zone 'Europe/Bruxelles'. Use an IANA id such as 'Europe/Brussels'."
    Console.WriteLine(error);
}

IReadOnlyList<DateTimeOffset> next = CronlynCron.GetNextOccurrences(
    "0 6 * * 1-5", "Europe/Brussels", after: DateTimeOffset.UtcNow, count: 5);
```

- `TryParse` never throws: it returns `false` with the scheduler's message for an invalid expression or time zone, and `The cron expression is empty.` for a null or blank one. It accepts `H` as it stands.
- `GetNextOccurrences` returns the occurrences strictly after `after`, in the schedule's local offset; a null time zone is UTC. It throws `ArgumentException` for an invalid expression or time zone and `ArgumentOutOfRangeException` when `count` is not between 1 and 100.
- `H` depends on the recurring job's name: pass `recurringJobName`, and the times are the ones `GetNextOccurrencesAsync` previews for that job. Without it, `GetNextOccurrences` throws an `ArgumentException` for an `H` expression.
- Calendars, `StartAt`, `EndAt` and `MaxOccurrences` are not applied: this previews a cron, not a recurring job. Use `IJobScheduler.GetNextOccurrencesAsync` for a recurring job's real next runs.

### Fixed intervals

Cron cannot run "every 45 minutes": `*/45` runs at :00 and :45. An `Interval` can:

```csharp
cronlyn.AddHourlySyncJob(job => job.RunOn(new RecurringSchedule
{
    Interval = TimeSpan.FromMinutes(45),
    StartAt = new DateTimeOffset(2026, 12, 4, 10, 30, 0, TimeSpan.Zero),
}));
```

- Occurrences fall at `StartAt` plus whole intervals: 10:30, 11:15, 12:00. A `StartAt` in the past keeps its slots, and the first occurrence is the first slot after registration. Without `StartAt`, the slots start at the registration, and the first occurrence is one interval later.
- An interval of whole days steps the local date in the schedule's time zone and keeps the local time: every 14 days from Saturday 20 March 2027 at 09:00 in `Europe/Brussels` runs at 09:00 on 3 April too, after the clocks went forward. A shorter interval counts elapsed time and ignores the clock change.

With `AfterCompletion = true`, the interval starts when the previous run of the recurring job ends, whatever its outcome (a triggered run counts; a run waiting for a retry has not ended):

```csharp
cronlyn.AddHourlySyncJob(job => job.RunOn(new RecurringSchedule { Interval = TimeSpan.FromMinutes(10), AfterCompletion = true }));
```

Runs of 3 minutes start at 10:10, 10:23, 10:36. Such a recurring job never has more than one execution waiting, so the overlap and misfire policies do not apply to it: after downtime it runs once. Its preview shows only the next occurrence, once the previous run has ended, and it cannot be [backfilled](#backfill-a-past-range) (`CRN-SCHED-INVALID`).

### Start, end and a maximum number of occurrences

```csharp
cronlyn.AddSendReminderJob(job => job.RunOn(new RecurringSchedule
{
    Cron = "0 9 * * *",
    StartAt = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero),
    EndAt = new DateTimeOffset(2027, 1, 31, 23, 59, 59, TimeSpan.Zero),
    MaxOccurrences = 10,
}, payload: new ReminderPayload(42)));
```

No occurrence comes before `StartAt` or after `EndAt`; an occurrence at either instant runs. `MaxOccurrences` counts the occurrences that got an execution, including those skipped for an [overlap](#overlapping-runs); occurrences a calendar skips and misfires the policy drops do not count, nor triggered runs and backfills. Once a recurring job has ended, it has no next occurrence; it stays listed with its history until it is removed, and a later `EndAt` or a higher `MaxOccurrences` revives it.

### Time zones and daylight saving time

Schedules follow the wall clock of their time zone. On the two days a year when the clock changes:

| Day | What happens | Example, a job at 02:30 in `Europe/Brussels` |
| --- | --- | --- |
| Clocks go forward | An occurrence that falls in the missing hour runs at the first valid time after it | 2027-03-28: runs once at 03:00 |
| Clocks go back | An occurrence that falls in the repeated hour runs once, at the first of the two times | 2026-10-25: runs once, at the first 02:30 |

This table applies to schedules at fixed times, and to intervals of whole days. A daily interval that started at 02:15 runs at 03:00 on 2027-03-28 and at 02:15 again from the next day, with or without `StartAt`; its preview and its backfills list the same times. A cron with `*`, a range or a step in its seconds, minutes or hours field runs on elapsed time instead: during the repeated hour it runs in both offsets, so `*/15 * * * *` runs 8 times between 02:00 and 03:00 that day. So does an interval shorter than a day: hourly from 00:00 that night, it runs at 00:00, 01:00, 02:00 (summer time), 02:00 (winter time) and 03:00.

### Misfires

An occurrence is misfired when it should have run while no node was up: a node finds it later than the misfire threshold, 1 minute by default. One found within the threshold, for example at 11:01:00 for an 11:00 occurrence, is not misfired and runs normally, whatever the policy. When a node starts again, the misfire policy decides how many catch-up executions to create:

| Policy | Catch-up runs | Executions after downtime from 10:05 to 13:05 (13:00 is late), for a job at minute 0 of every hour | Executions with a restart at 13:00:30 instead (13:00 is on time) |
| --- | --- | --- | --- |
| `Skip` | None | 0 | 1 (13:00) |
| `RunOnce` (default) | One, whatever the number missed, and none when an occurrence is due within the threshold: one execution per downtime | 1 (13:00) | 1 (13:00) |
| `RunAll` | One per missed occurrence | 3 (11:00, 12:00, 13:00) | 3 (11:00, 12:00, 13:00) |

With `RunOnce`, a restart shortly after an occurrence runs that occurrence once: the missed ones before it are dropped and counted by `cronlyn.jobs.misfired`, rather than run back to back with it.

```csharp
cronlyn.MisfireThreshold = TimeSpan.FromMinutes(5);
cronlyn.AddHourlySyncJob(job =>
{
    job.Misfire = MisfirePolicy.RunAll;
    job.RunOn("0 * * * *");
});
```

The threshold is set once, for the whole application. The job's `Misfire` applies to each of its recurring jobs. The overlap policy does not skip catch-up executions; with `BufferOne` or `CancelPrevious` they run one after another.

### Overlapping runs

When an occurrence comes due while the previous run of the same recurring job is still running, the overlap policy decides:

| Policy | What happens |
| --- | --- |
| `Skip` (default) | The occurrence is recorded as `Skipped`; no second run starts |
| `Allow` | The occurrence runs alongside the previous run |
| `BufferOne` | The occurrence waits and starts as soon as the previous run ends; if one is already waiting, the new one is `Skipped` |
| `CancelPrevious` | The previous run is cancelled (its `CancellationToken` is signalled; a run of the recurring job still waiting never runs) and the occurrence starts once it has stopped |

```csharp
cronlyn.AddHourlySyncJob(job => job.Overlap = OverlapPolicy.BufferOne);
```

The policy applies per recurring job: the 07:00 run of `sync-customer-42` never skips the one of `sync-customer-43`. To keep a whole job to one run at a time, set `job.MaxConcurrency = 1` ([concurrency limits](execution.md#concurrency-limits)). With `BufferOne` and `CancelPrevious`, the storage never lets two runs of one recurring job be `Running` at once, across nodes, after a crash and for catch-up runs alike. [Triggered](#pause-resume-trigger) runs and backfills are manual: they run whatever the policy. With `CancelPrevious`, a job that ignores its token delays the next run until it ends.

`Skip` decides when an occurrence comes due, against the runs of that recurring job that are `Running` on any node: a run held by another node skips the occurrence too. It does not look at an occurrence that is still waiting, so one that was inserted while the previous one was only `Enqueued` is not skipped and can run alongside the next one on another node. Use `BufferOne` for a strict one-at-a-time guarantee across nodes.

## Holidays and calendars

A calendar lists the times when a job does not run. A job, a recurring job or one call names it in one of two ways:

- `SkipOn`: an execution due at a blocked time is recorded as `Skipped`, with the reason in its metadata (`cronlyn.skip_reason`), shown on its dashboard page;
- `PostponeOn`: an execution due at a blocked time is due at the next instant its calendars allow, with the original time in its metadata (`cronlyn.postponed_from`, `cronlyn.postpone_reason`).

### Define a calendar

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddCalendar("be-holidays", [new DateOnly(2026, 12, 25), new DateOnly(2027, 1, 1)]);
    cronlyn.AddCalendar("outside-business-hours", calendar => calendar
        .InTimeZone("Europe/Brussels")
        .On(DayOfWeek.Saturday, DayOfWeek.Sunday)
        .Between(new TimeOnly(18, 0), new TimeOnly(8, 0))
        .On(new DateOnly(2026, 12, 25), new DateOnly(2027, 1, 1)));
    cronlyn.AddCalendar("weekends", calendar => calendar
        .On(DayOfWeek.Saturday, DayOfWeek.Sunday)
        .Except(new DateOnly(2026, 12, 19))); // a working Saturday
});
```

| Method | Blocks |
| --- | --- |
| `On(params DayOfWeek[])` | Those days of the week |
| `On(params DateOnly[])` | Those dates; `AddCalendar(name, dates)` is the short form |
| `EveryYearOn(month, day)` | That date every year, such as 25 December |
| `Between(from, to)` | Every day from `from` (included) to `to` (excluded); when `to` is before `from`, the window crosses midnight: `Between(18:00, 08:00)` blocks the night. Equal times fail the start |
| `Holidays(provider)` | The dates of a [holiday provider](#holiday-providers) |
| `Except(params DateOnly[])` | Nothing on those dates, even if a rule above blocks them: a working Saturday |

Calling `AddCalendar` again with the same name adds to the calendar. A calendar's time zone is the one of `InTimeZone`, else the recurring job's, else UTC. The 02:00 Brussels run of 25 December is blocked by `be-holidays` whatever its UTC time.

A job or a declared recurring job that names a calendar never added fails the start of the application, with a message naming the calendar. A recurring job stored at runtime that names a calendar this node does not know (deleted since, or added by a newer version during a rolling deploy) never stops the application: it is left alone, a warning names it, and the node looks at it again a minute later.

### Skip or postpone

```csharp
cronlyn.AddNightlyReportJob(job => job
    .RunOn("0 2 * * *", "Europe/Brussels")
    .SkipOn("be-holidays")                    // a shared calendar
    .SkipOn(new DateOnly(2026, 12, 24)));    // or dates of this job only
cronlyn.AddSendSmsJob(job => job.PostponeOn("outside-business-hours"));
```

A calendar named on the job applies to every execution of the job, recurring or not; a recurring job adds its own with `RecurringSchedule.SkipOn` and `PostponeOn`, and one call with `EnqueueOptions`. All of them apply together, and a skip wins: postponing looks for the next instant that none of the execution's calendars block, so it jumps over the dates the job skips. It looks at most 366 days ahead; beyond, the execution is `Skipped` with the reason `no time allowed by calendar 'never' within 366 days`.

A postponed time that falls in the hour skipped when the clocks go forward moves to the first valid instant after it. A postponed execution keeps its occurrence, so it is still created once, and it runs before the recurring job's next allowed occurrence or not at all: a monthly payroll on the 25th that falls on a Saturday runs on Monday the 27th, but an hourly job postponed out of the night runs once, at the 08:00 occurrence, and the night's occurrences are `Skipped`. A retry that would fall in a blocked time is postponed too, whatever the policy: a text message that fails at 21:59 waits for the morning.

The skip reasons name the rule: `holiday 2026-12-25` (dates of the job), `holiday 2026-12-25 in calendar 'be-holidays'` (dates, yearly dates and holiday providers), `Saturday in calendar 'weekends'`, `18:00-08:00 in calendar 'outside-business-hours'`. [Backfills](#backfill-a-past-range) skip the same occurrences.

### Holiday providers

Public holidays change every year; a provider supplies them:

```csharp
builder.Services.AddSingleton<BelgianHolidays>();
builder.Services.AddCronlyn(cronlyn =>
    cronlyn.AddCalendar("be-holidays", calendar => calendar.Holidays(services => services.GetRequiredService<BelgianHolidays>())));

public sealed class BelgianHolidays : IHolidayProvider
{
    public ValueTask<IReadOnlyCollection<DateOnly>> GetHolidaysAsync(int year, CancellationToken cancellationToken)
        => ValueTask.FromResult<IReadOnlyCollection<DateOnly>>([new DateOnly(year, 1, 1), new DateOnly(year, 7, 21), new DateOnly(year, 12, 25)]);
}
```

Cronlyn asks for the years it needs and remembers each answer for one scheduler cycle or one enqueue call: 10,000 recurring jobs on `be-holidays` due at 06:00 make one call. The next cycle asks again, so a provider that calls a web service caches the answer itself. If the provider throws, the recurring job is looked at again a minute later (the error is logged) without holding back the others, and a one-off call fails with the exception.

### Calendars for one-off jobs

```csharp
await jobs.EnqueueAsync<SendSms>(new SmsPayload("+32470000000", "Your parcel is on its way"),
    new EnqueueOptions { PostponeOn = "outside-business-hours" });
```

An enqueued or delayed job is checked when it is stored: enqueued at 22:30 with the calendar above, it is `Scheduled` until 08:00 the next business day, and the dashboard shows that time. With `SkipOn`, a job due at a blocked time is stored as `Skipped`. An unknown calendar is refused with `CRN-SCHED-INVALID`.

## Backfill a past range

```csharp
var preview = await jobs.BackfillAsync("hourly-sync",
    DateTimeOffset.Parse("2026-12-04T05:00:00Z"), DateTimeOffset.Parse("2026-12-04T08:00:00Z"), dryRun: true);
var result = await jobs.BackfillAsync("hourly-sync",
    DateTimeOffset.Parse("2026-12-04T05:00:00Z"), DateTimeOffset.Parse("2026-12-04T08:00:00Z"));
// result.Occurrences: 05:00, 06:00, 07:00, 08:00; result.Created: those that had no execution yet
```

After an outage longer than the [misfire policy](#misfires) covers, or after fixing a bug in a job, `BackfillAsync` creates one execution per occurrence of a recurring job (by name) in a past range, both ends included, in its schedule's time zone. Each execution has the occurrence key of its slot, the key a node uses when it creates that occurrence, so an occurrence that already has an execution gets no second one: run the same backfill twice and the second creates nothing. The executions are due now and run like any other, under the job's concurrency and rate limits. The occurrences its [calendars](#holidays-and-calendars) skip are skipped as usual, and the range respects `StartAt` and `EndAt`. An interval without `StartAt` has the slots of the runs a node creates, before its last occurrence as well as after it.

The range must end at or before now and hold at most 1000 occurrences; otherwise the call is refused with `CRN-BACKFILL-RANGE` and nothing is created. `dryRun: true` returns the occurrences without creating anything. Each backfill is recorded in the audit log (`backfill`, with the range and how many executions it created). The dashboard's job page has a **Backfill** form with **Preview**, and agents have the MCP tool [`backfill_job`](mcp.md#tools), with a dry run; all three need the `Trigger` permission (`jobs:write`).

## Manage recurring jobs at runtime

### Add or update

```csharp
int customerId = 42;
RecurringJobChange change = await jobs.AddOrUpdateRecurringAsync<SyncCustomer>(
    $"sync-customer-{customerId}",
    new RecurringSchedule { Cron = "0 6 * * 1-5", TimeZone = "Europe/Brussels", SkipOn = "be-holidays" },
    new SyncCustomerPayload(customerId));
```

`AddOrUpdateRecurringAsync` creates the recurring job, or replaces its schedule and payload: every field, so a null `TimeZone` means UTC and a new payload is never dropped. It returns:

| Result | When | Audit log |
| --- | --- | --- |
| `Created` | The name did not exist | `schedule-recurring` |
| `Updated` | The schedule or the payload changed | `update-schedule` |
| `Unchanged` | Same schedule, same payload: nothing is written and `UpdatedAt` stays | none |

So calling it at every start of your application costs nothing. The pause state and its reason are not compared, and are kept. A name held by another job is refused with `CRN-RECURRING-CONFLICT`: a recurring job never changes its job. An invalid name (`customer 42`, `customer/42`) is refused with `CRN-SCHED-INVALID`. The overload `AddOrUpdateRecurringAsync(recurringJobName, jobName, schedule, payload)` takes the job by name and the payload as JSON, for tools and forms. The last write wins.

A change of timing (`Cron`, `Interval`, `AfterCompletion`, `TimeZone`, `StartAt`) restarts the schedule at the change: the next occurrence is the first one after the change under the new timing, nothing between the last occurrence and the change is caught up, and the occurrence count starts again. Changing `0 2 * * *` to `0 3 * * *` at 10:00 runs next at 03:00 the following day, not at once. Any other change (payload, calendars, end, maximum) keeps the schedule's place. The pause state and the history are kept either way.

`GetNextOccurrencesAsync(recurringJobName, jobName, schedule)` previews a schedule before you store it, for a confirmation step or a form: the name matters for `H`, and the job's calendars are applied.

### List and remove

```csharp
Page<RecurringJob> page = await jobs.QueryRecurringJobsAsync(jobName: "sync-customer");
Page<RecurringJob> next = await jobs.QueryRecurringJobsAsync(jobName: "sync-customer", cursor: page.NextCursor);
bool removed = await jobs.RemoveRecurringAsync("sync-customer-42");
```

`QueryRecurringJobsAsync` returns recurring jobs ordered by name, 50 per page by default (`limit`), with a cursor for the next page; without `jobName`, those of every job. Each has its name, job name, schedule, payload, source, pause state with its reason, who paused it and when, last occurrence, next due time (null once ended), occurrence count, and when and by whom it was last updated. `GetRecurringJobAsync(name)` returns one, or null.

`RemoveRecurringAsync` returns false when the name does not exist. A recurring job declared in code or configuration cannot be removed at runtime (`CRN-RECURRING-DECLARED`), since the next start would bring it back: pause it, or remove its declaration. Removal is recorded in the audit log (`remove-recurring`).

The same calls on the other surfaces:

- **HTTP API:** `GET`, `PUT` and `DELETE /v1/recurring-jobs/{name}`, `GET /v1/recurring-jobs` and `POST .../preview`; see [Recurring jobs](api.md#recurring-jobs). The [remote client](api.md#remote-client) implements these `IJobScheduler` methods with them.
- **MCP:** `list_recurring_jobs`, `schedule_job` with a `schedule`, and `remove_recurring_job`; see [Tools](mcp.md#tools).

### Pause, resume, trigger

| Call | Effect |
| --- | --- |
| `PauseRecurringAsync("nightly-report", reason: "Waiting for the schema migration")` | No new execution is created until it is resumed. The reason is optional (at most 500 characters) and shown with the pause in the dashboard, MCP, the HTTP API and the diagnosis |
| `ResumeRecurringAsync("nightly-report")` | Occurrences resume from the next one due; those missed while paused are not caught up. The pause reason is cleared |
| `TriggerRecurringAsync("nightly-report")` | An execution starts now; the next scheduled run does not move |

Each takes a recurring job name; a name that does not exist is refused with `CRN-NOT-FOUND`. Every change made at runtime is recorded in the audit log, with who made it.

**Executions already created are left alone.** Updating, pausing or removing a recurring job never changes the executions it already created: a waiting or running one runs with the payload it was created with, and removing a recurring job keeps its history. To stop them as well, [cancel](execution.md#cancellation) them.

### Code, configuration and runtime

| Source | Created by | Removed when |
| --- | --- | --- |
| `Code` | `job.RunOn(...)` | The declaration is deleted: the next start of a node that registers the job removes it |
| `Configuration` | [`AddRecurringJobs`](#recurring-jobs-from-configuration) | The entry is deleted or has `Enabled: false`: the next start of a node that reads the section removes it |
| `Runtime` | `AddOrUpdateRecurringAsync`, the dashboard, MCP, HTTP | `RemoveRecurringAsync` only |

**Declared and changed at runtime.** A declaration seeds its recurring job. A schedule changed at runtime is kept across restarts, until the declaration itself changes: then the declaration wins again. This way a deploy never silently undoes an operator's change, and a change in code always takes effect.

**Removed jobs.** At startup, a node removes only what it has evidence for: the recurring jobs declared in code for a job it registers but no longer declares, and the entries no longer declared in a configuration section it read. A node that registers only some jobs, reads no configuration, or finds its configuration section missing removes nothing else. Each removal is recorded in the audit log (`remove-recurring`, by `startup:<node name>`). A recurring job created at runtime is never removed at startup: if no node registers its job any more, it stays listed, never runs, and `RemoveRecurringAsync` removes it. During a rolling deploy, an old node that restarts declares its schedules again: finish the rollout before relying on a removal. An application in [client mode](storage-and-clustering.md#client-mode) never removes recurring jobs.

**Upgrading from 0.1.** 0.3 reads nothing 0.1 stored: go through 0.2 first, as [Upgrading](upgrading.md#from-02-to-03) describes.

**Many recurring jobs.** Nodes only read the recurring jobs that are due, through an index on their next due time, so thousands of per-customer schedules cost one query per second. Every change is a compare-and-set in storage, so concurrent edits from several nodes, the dashboard and agents never mix two definitions. A node claims an occurrence in storage before it builds the execution, so enqueue filters run once per occurrence, whatever the number of nodes. If that node stops between the claim and storing the execution, another node stores it a minute later, once.

## Recurring jobs from configuration

```csharp
cronlyn.AddRecurringJobs(builder.Configuration.GetSection("Cronlyn:RecurringJobs"));
```

```json
{
  "Cronlyn": {
    "RecurringJobs": {
      "sync-customer-eu": { "Job": "sync-customer", "Cron": "0 2 * * *", "TimeZone": "Europe/Brussels", "Payload": "{\"customerId\":1}", "SkipOn": "be-holidays" },
      "cleanup": { "Job": "cleanup", "Interval": "00:45:00", "Enabled": false }
    }
  }
}
```

Each entry is a recurring job named by its key. The keys are the properties of [`RecurringSchedule`](#the-recurringschedule-record), plus `Job` (required), `Payload` (the payload as a JSON string, so that its numbers and booleans keep their type) and `Enabled` (`true` by default). An entry with `Enabled: false` is not declared, so the next start removes its recurring job: switch one off in an environment with the variable `Cronlyn__RecurringJobs__cleanup__Enabled=false`. Times use the `hh:mm:ss` or `d.hh:mm:ss` format, dates ISO 8601.

The section is read when the application starts. An invalid entry fails the start with the path of the key at fault, such as `Cronlyn:RecurringJobs:cleanup:Interval`. Reading it uses no reflection, so it works under NativeAOT.

## Natural-language schedules

`IScheduleParser` turns plain English into a schedule:

```csharp
ScheduleParseResult result = await parser.ParseAsync("every weekday at 9am Brussels time");
// result.Schedule        { Cron = "0 9 * * 1-5", TimeZone = "Europe/Brussels" }, ready for AddOrUpdateRecurringAsync
// result.Cron            "0 9 * * 1-5" (null for an interval)
// result.TimeZone        "Europe/Brussels"
// result.NextOccurrences the next 5 occurrences, so a person or an agent can confirm
```

- Common phrases are parsed by local rules, with no network and no LLM:

  | Phrase | Schedule | Time zone |
  | --- | --- | --- |
  | every 15 minutes | `*/15 * * * *` | UTC |
  | every minute | `* * * * *` | UTC |
  | every 2 hours | `0 */2 * * *` | UTC |
  | every hour | `0 * * * *` | UTC |
  | every day at 6pm | `0 18 * * *` | UTC |
  | every weekday at 9am | `0 9 * * 1-5` | UTC |
  | every Monday at 08:30 | `30 8 * * 1` | UTC |
  | every Sunday at 02:00 Brussels time | `0 2 * * 0` | Europe/Brussels |
  | every day at 7am in America/New_York | `0 7 * * *` | America/New_York |
  | every weekday at 17:45 New York time | `45 17 * * 1-5` | America/New_York |
  | every Monday at noon UTC | `0 12 * * 1` | UTC |
  | on the second Monday of every month at 8am | `0 8 * * 1#2` | UTC |
  | on the last day of every month at 18:00 | `0 18 L * *` | UTC |
  | on the last Friday of every month at 17:00 | `0 17 * * 5L` | UTC |
  | every 45 minutes | interval `00:45:00` | UTC |
  | every 3 days at 09:00 | interval `3.00:00:00`, starting at the next 09:00 | UTC |
  | every 2 weeks on Monday at 09:00 Brussels time | interval `14.00:00:00`, starting next Monday at 09:00 | Europe/Brussels |

  An interval that divides its minute, hour or day evenly ("every 20 minutes", "every 6 hours") becomes a cron expression; any other ("every 45 minutes", "every 90 minutes", "every 24 hours") becomes a [fixed interval](#fixed-intervals). A result with a start time (`every 3 days at 09:00`) holds the start computed when the phrase was parsed: store it once, with `AddOrUpdateRecurringAsync`, MCP or the dashboard, rather than parse it for `RunOn` at every start, which would restart the cadence at each restart.
- If `Cronlyn.AI` is installed and an `IChatClient` is configured, unknown phrases fall back to the LLM. The result is the same: a schedule, a time zone and the next occurrences. The parser never changes a schedule; applying the result is up to the caller.
- An ambiguous phrase such as "twice a month" fails with code `CRN-SCHED-AMBIGUOUS`, and the error proposes at least two precise alternatives.
- Without an LLM, a phrase the rules do not recognize fails with code `CRN-SCHED-UNRECOGNIZED`.

The reverse also works:

```csharp
string text = parser.Describe("0 2 * * 0");                                              // "Every Sunday at 02:00"
string other = parser.Describe(new RecurringSchedule { Interval = TimeSpan.FromMinutes(45) }); // "Every 45 minutes"
```
