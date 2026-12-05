# Design: scheduling in 0.2.0

Status: proposal, for review before implementation. Scenarios: `tests/Cronlyn.Specs/Features/RecurringJobs.feature`, `ScheduleKinds.feature`, `Calendars.feature`, and the changed scenarios of `Scheduling.feature`, `NaturalLanguageSchedules.feature`, `MCPServer.feature`. Docs: `docs/scheduling.md` (rewritten recurring sections), `docs/mcp.md`, `docs/reference.md`, `docs/security.md`, `docs/execution.md`.

This page is not rendered by the site (it reads only `docs/*.md`) and is not listed in `llms.txt`: it is a review document, deleted or folded into the docs once the API ships.

## Goals

Match the best of Hangfire, Quartz.NET and TickerQ on scheduling, and go one step further where it is cheap:

| Gap | Best competitor | Cronlyn 0.2.0 | One step further |
| --- | --- | --- | --- |
| Several schedules per job, managed at runtime | Hangfire `AddOrUpdate(id)`, Quartz triggers, TickerQ cron tickers | Recurring jobs with their own id, payload, schedule, calendars and policies; add, update, list, remove from code, configuration, MCP (and the HTTP API and dashboard of OPS) | Idempotent upsert that reports `Created`/`Updated`/`Unchanged` and audits only real changes; code-declared schedules cannot be removed by accident |
| Schedules cron cannot express | Quartz simple, calendar-interval and daily-interval triggers, `H` | Fixed intervals (from a start or from the previous completion), start and end, maximum occurrences, `L`, `W`, `#`, `H` | Whole-day intervals keep the wall-clock time across DST (every 14 days at 09:00 stays at 09:00) |
| Overlap policies | Quartz `Skip`, `BufferOne`, `CancelPrevious`, `AllowAll` | The same four, per recurring job | |
| Misfire threshold | Quartz, global and per trigger | Global and per recurring job | |
| Calendars | Quartz's six kinds, TickerQ business calendars | Days of week, days of month, yearly dates, exact dates, daily windows across midnight, holiday providers, include/except composition; skip or postpone; for recurring, one-time and delayed jobs | The occurrence preview applies the calendars; an hourly job blocked overnight runs once in the morning, not once per blocked hour |
| Schedules from configuration | Quartz JSON/XML | `cronlyn.AddRecurringJobs(section)`, each entry switchable off | Same vocabulary as the C# record and the MCP/HTTP JSON |

## Concepts and the one decision everything follows from

**A recurring job is one schedule of a job type, with its own id.** Hangfire's model, kept under the name Cronlyn already uses. A job type (`[CronlynJob("sync-customer")]`) has zero, one or many recurring jobs (`sync-customer-42`, `sync-customer-43`). The id is global (unique across job types), so every existing call that takes a recurring job's name keeps a single, unambiguous key.

Migration falls out of it: the schedule written in code with `job.RunOn(...)` is the recurring job whose id is the job name, as today. Occurrence keys stay `{id}@{utc}`, identical for existing recurring jobs, so an upgrade never creates a second execution for an occurrence.

Three sources create recurring jobs:

| Source | Created by | Removed by |
| --- | --- | --- |
| `Code` | `job.RunOn(...)` at startup | Removing the declaration: the next start removes it |
| `Configuration` | `cronlyn.AddRecurringJobs(section)` at startup | Removing the entry or `Enabled: false`: the next start removes it |
| `Runtime` | `AddOrUpdateRecurringAsync`, MCP `schedule_job`, HTTP API, dashboard | `RemoveRecurringAsync`; or its job type disappears from the code |

A declared recurring job (`Code` or `Configuration`) can still be changed at runtime (as today: kept until the declaration changes), paused or triggered, but `RemoveRecurringAsync` refuses it with `CRN-RECURRING-DECLARED`: the next start would bring it back, so removal would be a lie. The fix in the error says to pause it or remove it from the code or configuration.

## Public API

```csharp
namespace Cronlyn;

// ---- The "when" of a recurring job. One value type for code, runtime, configuration, MCP and HTTP JSON.
public sealed record RecurringSchedule
{
    public string? Cron { get; init; }                 // 5 fields, or 6 with seconds first; L, W, # and H allowed
    public TimeSpan? Interval { get; init; }           // instead of Cron; at least 1 second
    public bool AfterCompletion { get; init; }         // with Interval: measured from the end of the previous run
    public string? TimeZone { get; init; }             // IANA id; UTC when null
    public DateTimeOffset? StartAt { get; init; }      // no occurrence before it (inclusive); the anchor of an Interval
    public DateTimeOffset? EndAt { get; init; }        // no occurrence after it (inclusive)
    public int? MaxOccurrences { get; init; }          // ends after this many occurrences
    public string? SkipOn { get; init; }               // calendar name: a blocked occurrence is recorded Skipped
    public string? PostponeOn { get; init; }           // calendar name: a blocked occurrence runs at the next allowed instant
    public OverlapPolicy? Overlap { get; init; }       // null: the job's Overlap
    public MisfirePolicy? Misfire { get; init; }       // null: the job's Misfire
    public TimeSpan? MisfireThreshold { get; init; }   // null: CronlynBuilder.MisfireThreshold
}

public enum OverlapPolicy { Skip, Allow, BufferOne, CancelPrevious }  // BufferOne and CancelPrevious are new

public sealed record RecurringJob                     // read model; breaking: Name, Cron, TimeZone, CodeCron, CodeTimeZone removed
{
    public required string Id { get; init; }
    public required string JobName { get; init; }
    public required RecurringSchedule Schedule { get; init; }
    public string? Payload { get; init; }             // JSON
    public RecurringJobSource Source { get; init; }
    public bool IsPaused { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastOccurrence { get; init; }
    public DateTimeOffset? NextDueAt { get; init; }   // null once ended (EndAt passed, MaxOccurrences reached)
    public int OccurrenceCount { get; init; }
    public long Revision { get; init; }               // +1 on every definition change (not on occurrences)
    public DateTimeOffset UpdatedAt { get; init; }
    public string? UpdatedBy { get; init; }
}

public enum RecurringJobSource { Code, Configuration, Runtime }
public enum RecurringJobChange { Created, Updated, Unchanged }

public sealed record RecurringJobQuery
{
    public string? JobName { get; init; }             // null: every job type
    public string? Cursor { get; init; }
    public int Limit { get; init; } = 50;             // ordered by Id, ordinal
}

public interface IJobScheduler
{
    // new
    Task<RecurringJobChange> AddOrUpdateRecurringAsync<TJob>(string recurringJobId, RecurringSchedule schedule, object? payload = null,
        CancellationToken cancellationToken = default) where TJob : class;
    Task<RecurringJobChange> AddOrUpdateRecurringAsync(string recurringJobId, string jobName, RecurringSchedule schedule,
        JsonElement? payload = null, CancellationToken cancellationToken = default);
    Task<bool> RemoveRecurringAsync(string recurringJobId, CancellationToken cancellationToken = default);
    Task<RecurringJob?> GetRecurringJobAsync(string recurringJobId, CancellationToken cancellationToken = default);
    Task<Page<RecurringJob>> QueryRecurringJobsAsync(RecurringJobQuery query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(RecurringSchedule schedule, string recurringJobId, int count = 5,
        CancellationToken cancellationToken = default);   // preview of a schedule not stored yet (dry runs, forms)
    Task<JobId> ScheduleAsync<TJob>(TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob;                          // review #17
    Task<JobId> ScheduleAsync<TJob>(DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob;

    // changed: the key is the recurring job id (review #20)
    Task PauseRecurringAsync(string recurringJobId, CancellationToken cancellationToken = default);
    Task ResumeRecurringAsync(string recurringJobId, CancellationToken cancellationToken = default);
    Task<JobId> TriggerRecurringAsync(string recurringJobId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string recurringJobId, int count = 5, CancellationToken cancellationToken = default);
    Task<BackfillResult> BackfillAsync(string recurringJobId, DateTimeOffset first, DateTimeOffset last, bool dryRun = false,
        CancellationToken cancellationToken = default);

    // removed (review #6): ScheduleRecurringAsync, UpdateRecurringAsync
}

public sealed class EnqueueOptions
{
    // existing members, plus:
    public string? SkipOn { get; init; }              // the job is recorded Skipped if due at a time the calendar blocks
    public string? PostponeOn { get; init; }          // the job is due at the next instant the calendar allows
}

public class JobBuilder
{
    public MisfirePolicy Misfire { get; set; } = MisfirePolicy.RunOnce;  // review #16: replaces MisfirePolicy { get; } and Misfire(...)
    public OverlapPolicy Overlap { get; set; } = OverlapPolicy.Skip;     // unchanged
}

public sealed class JobBuilder<TPayload> : JobBuilder
{
    public JobBuilder<TPayload> RunOn(string cron, string? timeZone = null, TPayload? payload = default);   // existing
    public JobBuilder<TPayload> RunOn(RecurringSchedule schedule, TPayload? payload = default, string? id = null);
}

public static class JobBuilderExtensions                  // review #3: fluent options keep the builder's type
{
    public static T RunOn<T>(this T job, string cron, string? timeZone = null) where T : JobBuilder;     // was an instance method
    public static T RunOn<T>(this T job, RecurringSchedule schedule, string? id = null) where T : JobBuilder;
    public static T SkipOn<T>(this T job, string calendar) where T : JobBuilder;                       // was an instance method
    public static T SkipOn<T>(this T job, params DateOnly[] dates) where T : JobBuilder;               // was an instance method
    public static T PostponeOn<T>(this T job, string calendar) where T : JobBuilder;
}

public sealed class CronlynBuilder
{
    public TimeSpan MisfireThreshold { get; set; } = TimeSpan.FromMinutes(1);
    public CronlynBuilder AddCalendar(string name, IEnumerable<DateOnly> dates);           // existing: shortcut for c => c.On(dates)
    public CronlynBuilder AddCalendar(string name, Action<CalendarBuilder> configure);
    public CronlynBuilder AddRecurringJobs(IConfiguration configuration);
}

public sealed class CalendarBuilder                       // every method adds times the calendar blocks
{
    public CalendarBuilder InTimeZone(string timeZone);
    public CalendarBuilder On(params DayOfWeek[] days);
    public CalendarBuilder On(params DateOnly[] dates);
    public CalendarBuilder OnDaysOfMonth(params int[] days);
    public CalendarBuilder EveryYearOn(int month, int day);
    public CalendarBuilder Between(TimeOnly from, TimeOnly to);    // daily window [from, to); crosses midnight when to <= from
    public CalendarBuilder Holidays(Func<IServiceProvider, IHolidayProvider> provider);
    public CalendarBuilder Include(string calendar);               // also block what another calendar blocks
    public CalendarBuilder Except(string calendar);                // never block what another calendar blocks
}

public interface IHolidayProvider
{
    ValueTask<IReadOnlyCollection<DateOnly>> GetHolidaysAsync(int year, CancellationToken cancellationToken);
}

public sealed record ScheduleParseResult { /* existing */ public required RecurringSchedule Schedule { get; init; } }  // Cron becomes null for an interval
public interface IScheduleParser { /* existing */ string Describe(RecurringSchedule schedule); }

public enum CronlynAction { /* existing */ Unschedule }  // remove a recurring job; jobs:write
public sealed record JobTarget { /* existing */ public string? RecurringJobId { get; init; } }
public enum DiagnosisCheck { /* existing; Holiday renamed */ CalendarSkipped, Postponed, Ended }

// JobExecution.RecurringJobName and JobQuery.RecurringJobName are renamed RecurringJobId (same values for existing data).
```

New error codes: `CRN-SCHED-INVALID`, `CRN-RECURRING-NOT-FOUND`, `CRN-RECURRING-CONFLICT`, `CRN-RECURRING-DECLARED` (constants in `CronlynErrorCodes`).

## Entry points, one snippet each

Several schedules declared in code. The first keeps the job name as its id:

```csharp
cronlyn.AddSyncCustomerJob(job => job
    .RunOn("0 2 * * *", "Europe/Brussels", new SyncPayload("eu"))
    .RunOn(new RecurringSchedule { Interval = TimeSpan.FromMinutes(45) }, new SyncPayload("us"), id: "sync-customer-us"));
```

At runtime, one per customer:

```csharp
RecurringJobChange change = await jobs.AddOrUpdateRecurringAsync<SyncCustomer>(
    $"sync-customer-{customer.Id}",
    new RecurringSchedule { Cron = "0 6 * * 1-5", TimeZone = customer.TimeZone, SkipOn = "be-holidays" },
    new SyncPayload(customer.Id));

Page<RecurringJob> page = await jobs.QueryRecurringJobsAsync(new RecurringJobQuery { JobName = "sync-customer" });
await jobs.RemoveRecurringAsync($"sync-customer-{customer.Id}");
```

Schedules cron cannot express:

```csharp
var every45 = new RecurringSchedule { Interval = TimeSpan.FromMinutes(45) };
var afterEachRun = new RecurringSchedule { Interval = TimeSpan.FromMinutes(10), AfterCompletion = true };
var biweekly = new RecurringSchedule
{
    Interval = TimeSpan.FromDays(14),
    StartAt = new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.FromHours(1)),
    TimeZone = "Europe/Brussels",
};
var campaign = new RecurringSchedule { Cron = "0 9 * * *", EndAt = new DateTimeOffset(2027, 1, 31, 23, 59, 59, TimeSpan.Zero), MaxOccurrences = 10 };
var secondMonday = new RecurringSchedule { Cron = "0 8 * * 1#2" };
var spread = new RecurringSchedule { Cron = "H H(0-5) * * *" };   // a stable minute and hour between 00:00 and 05:59, per recurring job id
```

Calendars, for recurring and one-off jobs:

```csharp
cronlyn.AddCalendar("be-holidays", calendar => calendar
    .EveryYearOn(12, 25).EveryYearOn(1, 1)
    .Holidays(services => services.GetRequiredService<BelgianHolidays>()));
cronlyn.AddCalendar("outside-business-hours", calendar => calendar
    .InTimeZone("Europe/Brussels")
    .On(DayOfWeek.Saturday, DayOfWeek.Sunday)
    .Between(new TimeOnly(18, 0), new TimeOnly(8, 0))
    .Include("be-holidays"));

cronlyn.AddSendSmsJob(job => job.PostponeOn("outside-business-hours"));      // every execution of the job
await jobs.EnqueueAsync<CallCustomer>(payload, new EnqueueOptions { PostponeOn = "outside-business-hours" });  // one call
```

Policies and threshold:

```csharp
cronlyn.MisfireThreshold = TimeSpan.FromMinutes(5);
cronlyn.AddHourlySyncJob(job =>
{
    job.Overlap = OverlapPolicy.BufferOne;
    job.Misfire = MisfirePolicy.RunAll;
    job.RunOn(new RecurringSchedule { Cron = "0 * * * *", MisfireThreshold = TimeSpan.FromMinutes(15) });
});
```

From configuration:

```csharp
cronlyn.AddRecurringJobs(builder.Configuration.GetSection("Cronlyn:RecurringJobs"));
```

```json
{
  "Cronlyn": {
    "RecurringJobs": {
      "sync-customer-eu": { "Job": "sync-customer", "Cron": "0 2 * * *", "TimeZone": "Europe/Brussels", "Payload": "{\"region\":\"eu\"}", "SkipOn": "be-holidays" },
      "cleanup": { "Job": "cleanup", "Interval": "00:45:00", "Enabled": false }
    }
  }
}
```

## Semantics

### Ids

- 1 to 200 characters, no white space or control character; compared ordinally. Anything else is `CRN-SCHED-INVALID`.
- Global across job types. `AddOrUpdateRecurringAsync` with an id that belongs to another job type is refused with `CRN-RECURRING-CONFLICT`: the payload type and the permission rules differ, so silently changing the job type (Hangfire's behaviour) would be a security and data bug.
- Two declarations (code or configuration) with the same id fail the start, naming both.
- Every member that takes an id and finds nothing throws `CRN-RECURRING-NOT-FOUND`; `RemoveRecurringAsync` returns false instead (idempotent, like `DeleteAsync`); `GetRecurringJobAsync` returns null.

### Idempotent `AddOrUpdateRecurringAsync`

- Replaces every field of the definition: schedule and payload (fixes review #6: no field is "kept when null", so a null time zone means UTC).
- The schedule and payload are validated before anything is stored (`CRN-SCHED-INVALID`, or the payload check of `EnqueueAsync`). Calendars must be registered.
- Returns `Created`, `Updated` or `Unchanged`. `Unchanged` (same schedule and payload) writes nothing, bumps no revision and adds no audit entry, so calling it at every start of an app is free. `Created` is audited as `schedule-recurring`, `Updated` as `update-schedule` (existing action names), with the new definition as arguments.
- Pause state, creation time, occurrence count and history are kept.
- **Cursor.** A change of the timing (`Cron`, `Interval`, `AfterCompletion`, `TimeZone`, `StartAt`) restarts the schedule at the change: the first occurrence under the new timing is strictly after the change, occurrences between the last one and the change are not caught up, and the occurrence count restarts at 0. A change of anything else (payload, calendars, end, maximum, policies) keeps the cursor. This fixes a latent bug: today, changing `0 2 * * *` to `0 3 * * *` at 10:00 after the 02:00 run makes the 03:00 occurrence of the same morning a misfire, and `RunOnce` runs it at once. A scenario covers it.
- On a declared recurring job: allowed, and kept across restarts until the declaration changes (today's rule, generalized from `CodeCron`/`CodeTimeZone` to a fingerprint of the declared schedule and payload). Its source stays `Code` or `Configuration`.

### Occurrences in flight

An execution keeps what it was created with. Updating, pausing or removing a recurring job never touches executions already created (waiting, running or retrying): they run with their payload. Removing keeps the executions and their history (their `RecurringJobId` stays, the dashboard shows the id as removed). To stop them too, cancel them; the docs say so. The one exception is `CancelPrevious`, by definition.

### Multi-node consistency

- Every definition change is one compare-and-set per id in storage, on (`Revision`, `LastOccurrence`); the core reads, computes and writes, and retries on a conflict. No provider computes a schedule.
- Every node runs the scheduler loop as today. Each occurrence is created once through its occurrence key; the advance of the cursor is a compare-and-set on (`Revision`, `LastOccurrence`) that does not bump the revision, so an edit made between a node's read and its advance makes the advance fail and the node recomputes at the next poll, never with the old definition.
- The loop only reads recurring jobs that are due (`NextDueAt <= now`, not paused, job type registered on that node), so 10,000 per-customer schedules cost one indexed query per second, not 10,000 rows. Today every node reads every recurring job every second.
- Startup on several nodes at once: seeding is the same compare-and-set, so concurrent starts converge.

### Schedule kinds

- Exactly one of `Cron` and `Interval`. `AfterCompletion` needs `Interval`. `EndAt` after `StartAt`. `MaxOccurrences` at least 1. `Interval` at least 1 second. Otherwise `CRN-SCHED-INVALID`, whose message names the field.
- **Cron extras.** Cronos already parses `L`, `LW`, `15W`, `5L` and `MON#2`: they are documented, tested and accepted by `CRN010`. **`H`** is new: in any field, `H` is a value of the field's range picked from a stable hash: FNV-1a (32 bits) over the UTF-8 bytes of `{recurringJobId}/{position}`, the position of the field in the expression from 0, never `string.GetHashCode`; `H` is `min + hash % (max - min + 1)`, so it never changes across restarts, versions or nodes. Forms: `H`, `H/n` (a stable offset below `n`, then every `n`), `H(a-b)` and `H(a-b)/n`. In day of month, `H` picks from 1 to 28. The expansion happens before Cronos parses the expression; previews show the real times.
- **Fixed interval.** Occurrences at `anchor + k × Interval`, with `anchor = StartAt`, else the recurring job's creation. Without `StartAt`, the first occurrence is one interval after creation (strictly after, as for cron today). An interval that is a whole number of days steps the local date in the time zone and keeps the local time, with the cron DST rules (a time in the missing hour runs at the first valid time after it; a repeated time runs once, the first). Shorter intervals are elapsed time, unaffected by DST.
- **From completion** (`AfterCompletion`). The next occurrence is `Interval` after the previous run of this recurring job reached a final state (a triggered run included; retries are not final). Never more than one waiting, so the overlap and misfire policies do not apply; after downtime it runs once. Implementation without any completion hook: when due, the loop looks at the latest execution of the recurring job; if it is still waiting or running, the job's `NextDueAt` moves one interval later; if it finished at `F`, the next occurrence is due at `F + Interval`. Each check after `F` lands before `F + Interval`, so the run is never late. `GetNextOccurrencesAsync` returns only the next one, when it is known. Backfill refuses it (`CRN-SCHED-INVALID`: no fixed occurrences).
- **Start, end, maximum.** No occurrence before `StartAt` or after `EndAt` (both inclusive). `MaxOccurrences` counts occurrences that got an execution, an overlap skip included; occurrences a calendar skips and misfires the policy drops do not count, nor triggers and backfills. Once ended, `NextDueAt` is null; the recurring job stays listed (history), shown as ended, until removed. Raising `EndAt` or `MaxOccurrences` revives it.

### Overlap policies

The scope becomes the recurring job, not the job type: customer 42's run never skips customer 43's. Job-wide exclusion stays `MaxConcurrency = 1`.

| Policy | Occurrence due while the previous run of the same recurring job is running |
| --- | --- |
| `Skip` (default) | Recorded `Skipped`, as today |
| `Allow` | Runs alongside |
| `BufferOne` | Waits and starts when the previous run ends; if one is already waiting, the new one is `Skipped` |
| `CancelPrevious` | The previous executions of the recurring job are cancelled (a waiting one never runs, a running one has its token signalled) and the new one starts once the running one has stopped |

Decided atomically by the storage when the occurrence is inserted, so two nodes never both buffer. A job that ignores its token delays the next `CancelPrevious` run until it ends; the docs say so. Catch-up runs (`RunAll`) keep running one after another, as today.

### Misfire threshold

`cronlyn.MisfireThreshold` (default 1 minute) and `RecurringSchedule.MisfireThreshold`. The scheduler loop, the `Misfired` diagnosis and the `cronlyn-job:<name>` health check use the recurring job's threshold. Must be positive (`CRN-SCHED-INVALID`).

### Calendars

- **A calendar lists the times a job does not run**: the model of today's `AddCalendar(name, dates)` and of Quartz. A job refers to it in one of two ways: `SkipOn` (a blocked execution is recorded `Skipped`, as today) or `PostponeOn` (it is due at the next allowed instant). The calendar itself has no polarity, so the same `be-holidays` serves both.
- Rules (all add blocked times): days of week, exact dates, days of month, dates every year, daily windows (`Between(18:00, 08:00)` crosses midnight; `[from, to)`), holidays from an `IHolidayProvider`, `Include(other)`; `Except(other)` removes what another calendar blocks (a working Saturday). An instant is blocked when an own or included rule blocks it and no excepted calendar does. Cycles, unknown names and windows of zero length fail the start.
- **Time zone**: the calendar's (`InTimeZone`), else the recurring job's, else UTC. Today's rule (the occurrence's local date in the schedule's zone) is the fallback. An included or excepted calendar without its own zone uses the zone of the calendar that names it.
- **Where they apply**: job-level (`job.SkipOn`, `job.PostponeOn`: every execution of the job type, one-off or recurring), recurring job (`RecurringSchedule.SkipOn`, `PostponeOn`) and one call (`EnqueueOptions.SkipOn`, `PostponeOn`). All apply together. A skip wins over a postpone.
- **Postponing** looks for the first instant no calendar of the execution blocks (skip calendars included), at most 366 days ahead; beyond, the execution is `Skipped` with the reason `no time allowed by calendar 'x' within 366 days`. The moved execution keeps its occurrence key, so it is still created once; its metadata has `cronlyn.postponed_from` (the original instant, UTC ISO-8601) and `cronlyn.postpone_reason`.
- **Recurring jobs do not pile up**: a blocked occurrence is postponed only if it lands before the recurring job's next allowed occurrence; otherwise it is skipped, since that occurrence runs anyway. An hourly job blocked from 18:00 to 08:00 runs once at 08:00 (the regular occurrence), not 14 times. A monthly payroll on the 25th that falls on a Saturday runs on Monday the 27th.
- **Retries** of an execution with calendars are postponed out of blocked times, whatever the policy: skipping a retry would drop work, and an SMS retried at 22:05 must still wait for the morning.
- **One-off jobs** are evaluated when they are enqueued (`DueAt` is the postponed time, visible in the dashboard), not at claim time.
- **Holiday providers** are called when an execution is evaluated, with the years it needs; Cronlyn does not cache their answers (a provider that calls a web service caches itself). A provider that throws makes the recurring job wait for the next poll (logged as an error, the cursor does not move); for a one-off job the exception reaches the caller.
- **Skip reasons** (`cronlyn.skip_reason`): `holiday 2026-12-25` (job dates), `holiday 2026-12-25 in calendar 'be-holidays'` (dates, yearly dates, providers), `Saturday in calendar 'x'`, `day 31 of the month in calendar 'x'`, `18:00-08:00 in calendar 'x'`. Existing strings are unchanged.
- **Previews** (`GetNextOccurrencesAsync`, MCP dry runs) apply the calendars: skipped occurrences are left out, postponed ones appear at their new time. Today's preview lists holidays as if they ran.

### Configuration

- `cronlyn.AddRecurringJobs(configuration)`: each child section is a recurring job whose key is its id. Keys: `Job` (required), `Cron` or `Interval` (`hh:mm:ss` or `d.hh:mm:ss`), `AfterCompletion`, `TimeZone`, `StartAt`, `EndAt`, `MaxOccurrences`, `SkipOn`, `PostponeOn`, `Overlap`, `Misfire`, `MisfireThreshold`, `Payload` (a JSON string), `Enabled` (default `true`). The names are the record's, so the C#, JSON and configuration vocabularies are one.
- `Enabled: false` makes the entry not declared: removed at the next start like a removed `RunOn`. Off for one environment with `Cronlyn__RecurringJobs__cleanup__Enabled=false`.
- Read at startup only. An invalid entry fails the start with the key path (`Cronlyn:RecurringJobs:cleanup:Interval: ...`).
- Read with `IConfiguration` indexers, no binder and no reflection: NativeAOT-safe.

### Startup

In order: validate calendars and declarations (start fails on an error), seed every declared recurring job (insert, or overwrite when its fingerprint changed, else keep the runtime state), then (not in client mode) remove declared recurring jobs no longer declared, and runtime ones whose job type is gone (today's rule). Recurring jobs with a null `NextDueAt` that are neither paused nor ended get it computed (rows migrated from 0.1).

**Behaviour change on removal.** Today a job whose `RunOn` is deleted but whose class stays keeps running its recurring job forever, because only job types are compared. With 0.2 it is removed at the next start. A scenario covers it.

### Natural-language schedules

`ScheduleParseResult` gains `Schedule` (`RecurringSchedule`), which is what callers apply; `Cron` stays (null for an interval). New local rules:

| Phrase | Schedule |
| --- | --- |
| every 45 minutes | `Interval` 00:45:00 |
| every 90 minutes | `Interval` 01:30:00 |
| every 7 seconds | `Interval` 00:00:07 |
| every 5 hours | `Interval` 05:00:00 |
| every 3 days at 09:00 | `Interval` 3 days, `StartAt` the next 09:00 |
| every 2 weeks on Monday at 09:00 | `Interval` 14 days, `StartAt` the next Monday 09:00 |
| on the second Monday of every month at 8am | `0 8 * * 1#2` |
| on the last day of every month at 18:00 | `0 18 L * *` |
| on the last Friday of every month at 17:00 | `0 17 * * 5L` |

Intervals cron can express keep their cron (`every 15 minutes` is still `*/15 * * * *`), so no existing result changes. `Describe` covers the new forms. The scenario outline that expected `every 45 minutes` to be unrecognized changes accordingly; the LLM fallback scenario changes its phrase, since "first Monday" is now a local rule.

### MCP `schedule_job`

```text
schedule_job(jobName, payload?, recurringJobId?, schedule?, runAt?, delaySeconds?, skipOn?, postponeOn?, dryRun?)
```

- `schedule` is the `RecurringSchedule` JSON (`cron`, `interval`, `afterCompletion`, `timeZone`, `startAt`, `endAt`, `maxOccurrences`, `skipOn`, `postponeOn`, `overlap`, `misfire`, `misfireThreshold`). It replaces `cron` and `timeZone` (breaking).
- `recurringJobId` defaults to the job name (today's behaviour). The call is `AddOrUpdateRecurringAsync`; the result says `created`, `updated` or `unchanged`.
- `skipOn` and `postponeOn` apply to a one-off call (`runAt`, `delaySeconds` or now); for a recurring one they go in `schedule`.
- `dryRun` returns the validation result and the next 5 occurrences with calendars applied.
- Permissions: create is `Schedule`, update is `ChangeSchedule`, both `jobs:write`, checked against the rules with `JobTarget.RecurringJobId` set. `CRN-RECURRING-CONFLICT` and `CRN-RECURRING-DECLARED` reach the agent as tool errors.
- `pause_job` and `backfill_job` take a recurring job id (the job name still works for the declared one).

Listing and removing recurring jobs from MCP and HTTP belong to OPS (`list_recurring_jobs`, `remove_recurring_job` or equivalent): they call `QueryRecurringJobsAsync` and `RemoveRecurringAsync`, with `CronlynAction.Read` and `Unschedule`.

### Diagnosis

`DiagnoseAsync(jobName)` looks at every recurring job of the job type; each finding about one names its id. `Holiday` becomes `CalendarSkipped` (it also covers days of week, windows and providers); `Postponed` (an execution or the last occurrence was moved by a calendar) and `Ended` (`EndAt` passed or `MaxOccurrences` reached) are new.

### Permissions and audit

| Call | `CronlynAction` | Permission | Audit action |
| --- | --- | --- | --- |
| `AddOrUpdateRecurringAsync`, created | `Schedule` | `jobs:write` | `schedule-recurring` |
| `AddOrUpdateRecurringAsync`, updated | `ChangeSchedule` | `jobs:write` | `update-schedule` |
| `AddOrUpdateRecurringAsync`, unchanged | `ChangeSchedule` | `jobs:write` | none |
| `RemoveRecurringAsync` | `Unschedule` (new) | `jobs:write` | `remove-recurring` |
| Pause, resume, trigger, backfill | unchanged | `jobs:write` | unchanged, target = id |

The audit target is the recurring job id. Calls from code are not permission-checked (as today); the dashboard, MCP and HTTP surfaces check before calling.

## Storage changes

Written for the internal storage SPI (review #1 makes it internal; nothing here needs to be public). Every provider (in-memory, EF Core, Redis, a future MongoDB) implements them; the contract suite in `tests/Cronlyn.Storage.Tests` gets a case per rule.

### Recurring jobs: replaced section

| Member | Semantics |
| --- | --- |
| `Task<RecurringJob?> GetRecurringJobAsync(string id, CancellationToken)` | The recurring job with this id, or null (renamed parameter) |
| `Task<Page<RecurringJob>> QueryRecurringJobsAsync(RecurringJobQuery query, CancellationToken)` | A page ordered by `Id` (ordinal), filtered by `JobName` when set; opaque cursor stable under inserts. Replaces `GetRecurringJobsAsync` |
| `Task<IReadOnlyList<RecurringJob>> GetDueRecurringJobsAsync(DateTimeOffset now, IReadOnlyCollection<string> jobNames, int limit, CancellationToken)` | Not paused, `NextDueAt <= now`, `JobName` in `jobNames`, ordered by `NextDueAt` then `Id`, at most `limit`. Needs an index on (`IsPaused`, `NextDueAt`); Redis keeps a sorted set by `NextDueAt` |
| `Task<bool> SaveRecurringJobAsync(RecurringJobWrite write, CancellationToken)` | **Atomic per id.** With `ExpectedRevision = 0`: inserts `Job` with `Revision = 1` if the id is absent, else returns false. Otherwise: replaces every field with `Job`'s and sets `Revision = ExpectedRevision + 1`, only if the stored `Revision` equals `ExpectedRevision` and the stored `LastOccurrence` equals `ExpectedLastOccurrence`; else returns false and changes nothing. Used for seeding, upserts, pause and resume |
| `Task<bool> TryAdvanceRecurringJobAsync(RecurringJobAdvance advance, CancellationToken)` | **Atomic.** Sets `LastOccurrence`, `NextDueAt` and adds `OccurrencesAdded` to `OccurrenceCount`, only if the stored `Revision` and `LastOccurrence` equal the expected ones. Does not change `Revision`. `LastOccurrence` may stay the same (a from-completion job whose run is not finished moves only `NextDueAt`) |
| `Task<bool> RemoveRecurringJobAsync(string id, long? expectedRevision, CancellationToken)` | **Atomic.** Deletes it (when `expectedRevision` is set, only at that revision). Returns false when nothing was deleted. Executions are untouched |

Removed: `SeedRecurringJobAsync`, `GetRecurringJobsAsync`, `UpdateRecurringJobAsync`, `RemoveRecurringJobsExceptAsync` and the records `RecurringJobSeed`, `RecurringJobUpdate`. Seeding and pruning move to the core, on top of the members above. New internal records:

```csharp
internal sealed record RecurringJobWrite
{
    public required RecurringJob Job { get; init; }                 // the whole new row; Job.Revision is ignored
    public required long ExpectedRevision { get; init; }            // 0: insert
    public DateTimeOffset? ExpectedLastOccurrence { get; init; }
}

internal sealed record RecurringJobAdvance
{
    public required string Id { get; init; }
    public required long ExpectedRevision { get; init; }
    public DateTimeOffset? ExpectedLastOccurrence { get; init; }
    public DateTimeOffset? LastOccurrence { get; init; }
    public DateTimeOffset? NextDueAt { get; init; }
    public int OccurrencesAdded { get; init; }
}
```

The stored row: `Id` (key), `JobName`, `Schedule` (one JSON text column, written and read by the core's source-generated serializer, so a new schedule kind never needs a schema change), `Payload`, `Source`, `SeedFingerprint` (internal, opaque string), `IsPaused`, `CreatedAt`, `LastOccurrence`, `NextDueAt`, `OccurrenceCount`, `Revision`, `UpdatedAt`, `UpdatedBy`.

### Jobs

| Change | Semantics |
| --- | --- |
| `NewJob.RecurringJobName`, `JobExecution.RecurringJobName`, `JobQuery.RecurringJobName` renamed `RecurringJobId` | Same values (the id of a declared recurring job is its job name). EF Core: column rename; Redis: field rename on read, old name accepted |
| `NewJob.SkipIfRecurringJobRunning` (bool) replaced by `NewJob.Overlap` (`OverlapPolicy?`), stored on the job | `EnqueueAsync`, atomic with the existing checks, after the occurrence-key check: `Skip`: inserted `Skipped` when another execution with the same `RecurringJobId` is `Running` (today's rule). `BufferOne`: inserted `Skipped` when another is `Running` and another not yet started (`Scheduled`, `Enqueued`) with `Overlap = BufferOne` exists. `CancelPrevious`: every other execution with the same `RecurringJobId` that is `Scheduled` or `Enqueued` becomes `Cancelled`, every `Running` one gets `CancelRequested`, then the job is inserted. `Allow` or null: no check |
| `TryAcquireAsync` / `AcquireBatchAsync` | A job whose `Overlap` is `BufferOne` or `CancelPrevious` is claimable only while no other execution with the same `RecurringJobId` is `Running`. The index on (`RecurringJobId`, `State`) already exists |

No change for calendars, intervals, start/end, maximum, `H` or misfire thresholds: the core computes due times and passes plain `NewJob`s.

### Migrating 0.1 data

- Recurring rows: `Name` becomes `Id` and `JobName`; `Cron` and `TimeZone` become the `Schedule` JSON; `Revision` 1; `Source` `Code` when `CodeCron` is set, else `Runtime`; `NextDueAt` null (the startup step computes it). EF Core users get it through their next migration plus a data step the provider documents; Redis reads the old hash shape and rewrites it on first write.
- `SeedFingerprint` starts null, so the first start of 0.2 re-applies the schedules declared in code: a runtime change made under 0.1 to a declared recurring job is reset once. Release note; accepted, since keeping it would need the 0.1 comparison rules forever.

## Naming rationale

- **Recurring job**, not trigger or schedule, for the stored thing: the docs, dashboard, diagnosis and audit already say "recurring job", Hangfire users know it, and it keeps every existing name (`PauseRecurringAsync`, `TriggerRecurringAsync`). Quartz's "trigger" would rename everything for no gain.
- **`RecurringSchedule`** for the value, since it describes when (and how strictly) a recurring job recurs. The internal record of that name is replaced. Policies live in it because a per-recurring-job override needs one place, and Quartz puts misfire on the trigger too.
- **Properties, not factories** (`new RecurringSchedule { Interval = ... }`): one shape for C#, JSON and configuration; `with` expressions edit it; no static `Cron(...)` colliding with the `Cron` property. `RunOn("0 2 * * *")` stays the short path for the common case.
- **`AfterCompletion`** over Spring's fixed rate / fixed delay, which .NET developers rarely know.
- **`AddOrUpdateRecurringAsync`**: Hangfire's verb, unambiguous about upsert. `RemoveRecurringAsync` over `DeleteRecurringAsync`, because `DeleteAsync` deletes executions and this keeps them.
- **`recurringJobId`** for the parameter (review #20 asked for `jobName`): with several recurring jobs per job type, the key is no longer a job name, and calling it one would mislead.
- **`SkipOn` / `PostponeOn`**: verbs saying what happens on a blocked time; same names on the job builder, the record and `EnqueueOptions`.
- **`CalendarBuilder.On`, `Between`, `EveryYearOn`, `Include`, `Except`**: read as a sentence after the calendar's name ("outside-business-hours: on Saturday, Sunday, between 18:00 and 08:00, include be-holidays").
- **Style rule for `JobBuilder`** (review #16): a single value is a settable property (`Overlap`, `Misfire`, `Timeout`); an option that adds to a list or takes several arguments is a fluent generic extension that returns the caller's builder type (`RunOn`, `SkipOn`, `PostponeOn`; `RateLimit`, `RequireRole`, `RequireSuccessWithin` should follow, owned by CORE).

## Rejected alternatives

- **Recurring ids scoped per job type** (`(jobName, id)` keys): every API, URL, MCP argument and audit target would need two keys; Hangfire's global id is simpler and nobody asked for the same id under two types.
- **Random jitter** for load spreading: breaks deterministic previews and occurrence keys, and is untestable without seeding. `H` spreads load deterministically.
- **RRULE (RFC 5545)**: a second expression language to parse, validate in the analyzer and explain. Cron extras plus whole-day intervals cover the cases asked for ("second Monday", "every two weeks", "last weekday").
- **Calendar intervals in months**: `0 9 1 */3 *` covers "every 3 months"; whole-day intervals cover weeks.
- **A `Reject` policy for blocked one-off jobs** (TickerQ): the call returns an execution in state `Skipped` with the reason, which the caller can check. One fewer policy.
- **Calendars stored and edited at runtime, with revisions** (TickerQ): calendars come from code and configuration, holidays from providers. Runtime-editable calendars need a storage table, permissions and a dashboard editor; worth it only on demand.
- **Live reload of configuration schedules**: containers rarely change configuration without a restart, and reload would race the seeding of other nodes.
- **A `Payload` configuration object** converted to JSON: configuration flattens values to strings (`"42"`), so a typed payload would not round-trip. A JSON string is exact.
- **Evaluating calendars at claim time** for one-off jobs: the dashboard would show a due time the job will not keep. Enqueue-time evaluation plus retry postponement covers it.
- **Cancelling waiting executions on pause or removal**: today's behaviour keeps them, and silent cancellation would surprise; the docs show how to cancel.

## Open questions (with recommendations)

1. **Remove a recurring job with `jobs:write` or `jobs:delete`?** Recommended `jobs:write` (as the brief says): it removes a schedule, not executions; the audit entry keeps the definition, so it can be recreated; pausing (already `jobs:write`) has the same effect.
2. **Conditional writes for the dashboard and HTTP (lost updates)?** The storage supports them (`Revision`). Recommended: expose `RecurringJob.Revision` now, and add an `ifRevision` argument to the by-name `AddOrUpdateRecurringAsync` only when OPS's HTTP API needs ETags.
3. **Should `MaxOccurrences` count overlap skips?** Recommended yes (deterministic across nodes without reading the insert outcome); calendar skips do not count because the calendar removes those times from the schedule.
4. **Remove migrated 0.1 runtime changes once?** Recommended yes (see Migrating); the alternative keeps legacy comparison code forever.
5. **Holiday provider shape**: per year (`GetHolidaysAsync(year)`) rather than per date, so postponement scans need one call per year. Recommended as proposed.
6. **`AddOrUpdateRecurringAsync` on a declared id from the dashboard**: allowed (today's "change schedule"). Recommended: the dashboard labels such a change "until the next deploy that changes the code".

## Conflicts expected with other areas

- **Storage / CORE**: the SPI changes above; review #1 (storage internal) is assumed. Every provider and the contract suite change; EF Core needs a migration note.
- **OPS (HTTP API, new MCP tools)**: list and remove recurring jobs call `QueryRecurringJobsAsync` and `RemoveRecurringAsync`; `CronlynAction.Unschedule`; `schedule_job` arguments change here; RequireApproval for `schedule_job` (review #2) needs its arguments to include `schedule`.
- **Dashboard**: `RecurringJob.Name`, `Cron`, `TimeZone` are gone (`Id`, `JobName`, `Schedule`); the home page and job page list several recurring jobs per job type; "change schedule" calls `AddOrUpdateRecurringAsync` with the current payload; ended and postponed states.
- **Security / AUTH**: `JobTarget.RecurringJobId`, `CronlynAction.Unschedule`, the action table in security.md.
- **Execution / diagnosis**: `DiagnosisCheck.Holiday` renamed `CalendarSkipped`, new `Postponed` and `Ended`; diagnosis by job name covers every recurring job of the type; retries postponed by calendars; `Overlap` claim rule.
- **Observability**: the health check uses each recurring job's misfire threshold.
- **Generators (GEN)**: `CRN010` validates `H` forms, `L`/`W`/`#`, and the `Cron` of a `RecurringSchedule` object initializer passed to `RunOn`; `CRN031` covers `AddOrUpdateRecurringAsync<TJob>` payloads; the generated `Add<Job>Job` is unchanged.
- **Docs samples**: the new C# blocks in `docs/scheduling.md` fail "Keep code samples compilable" until the API exists, like every new scenario is red until implemented.
