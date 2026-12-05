# Design: scheduling in 0.2.0

Status: revision 2, after `review-scheduling.md` and the coordinator's `v020-decisions.md` (which win over this page). Scenarios: `tests/Cronlyn.Specs/Features/RecurringJobs.feature`, `ScheduleKinds.feature`, `Calendars.feature`, and the changed scenarios of `Scheduling.feature`, `NaturalLanguageSchedules.feature`, `MCPServer.feature`, `JobDiagnosis.feature`. Docs: `docs/scheduling.md` (rewritten recurring sections), `docs/mcp.md`, `docs/reference.md`, `docs/security.md`, `docs/execution.md`.

This page is not rendered by the site (it reads only `docs/*.md`) and is not listed in `llms.txt`: it is a review document, deleted or folded into the docs once the API ships.

Implementation starts on top of the FOUNDATION (OPS, PR A): storage internal, `JobFilter`, `QueryJobsAsync`, the renamed error codes (`CRN-NOT-FOUND`, `CRN-SCHED-INVALID`, `CRN-RECURRING-CONFLICT`, `CRN-RECURRING-DECLARED`), `AddSecurity`, generic fluent `JobBuilder` extensions. This page only lists what SCHEDULING adds on top.

## Revision 2: what changed

| Topic | Revision 1 | Revision 2 |
| --- | --- | --- |
| Key | `Id`, `recurringJobId`, column rename | `Name`, `recurringJobName`, `RecurringJobName`; no rename anywhere |
| Name rule | 1-200 characters, no white space | `^[A-Za-z0-9][A-Za-z0-9._:@-]{0,199}$`, a `[GeneratedRegex]` (URL-safe) |
| `RecurringSchedule` | Timing plus `Overlap`, `Misfire`, `MisfireThreshold` | Timing only; policies stay on `JobBuilder`, the threshold is global |
| `RecurringJob` | Public `Revision`, no pause reason | `Revision` internal; `PauseReason`, `PausedBy`, `PausedAt` (set by OPS's pause reason) |
| Listing | `QueryRecurringJobsAsync(RecurringJobQuery)` | `QueryRecurringJobsAsync(string? jobName = null, string? cursor = null, int limit = 50, ct)`; no query type |
| Not found | `CRN-RECURRING-NOT-FOUND` | `CRN-NOT-FOUND` |
| Preview | `GetNextOccurrencesAsync(schedule, id, count)` | `GetNextOccurrencesAsync(recurringJobName, jobName, schedule, count)`, so the job's calendars apply |
| `RunOn` | `RunOn(schedule, payload, id)` | `RunOn(schedule, recurringJobName, payload)`, same order in both overloads |
| BufferOne, CancelPrevious | Claim checks "no other Running" | The storage enforces one Running job per recurring job, atomically with the claim |
| Stuck recurring jobs | Undefined | A job that cannot advance moves `NextDueAt` 1 minute on, so it never starves the others |
| Stored unknown calendar | Failed the start | Warning, the job is left alone; only declarations are checked at startup |
| Startup removal | Any declared row not declared on this node; runtime rows of unknown job types | `Code` rows only for job types this node registers, `Configuration` rows only from a section this node read, `Runtime` rows never; audited |
| 0.1 runtime edits | Reset once | Kept, through a `0.1:` fingerprint shim removed in 0.3 |
| Holiday providers | Called every time | One call per (calendar, year) per scheduler cycle or enqueue call |
| `CalendarBuilder` | `Include`, `Except(name)`, `OnDaysOfMonth` | Removed; `Except(params DateOnly[])` covers the working Saturday |
| `Between(t, t)` | Contradictory | Fails the start; crosses midnight only when `to < from` |
| Occurrence creation | Insert, then advance | Win the advance first (with a pending marker), then build and insert; enqueue filters run once per occurrence; a crash between the two is taken over after 1 minute |

## Goals

| Gap | Best competitor | Cronlyn 0.2.0 | One step further |
| --- | --- | --- | --- |
| Several schedules per job, managed at runtime | Hangfire `AddOrUpdate(id)`, Quartz triggers, TickerQ cron tickers | Recurring jobs with their own name, payload, schedule and calendars; add, update, list, remove from code, configuration, MCP, the HTTP API and the dashboard | Idempotent upsert that reports `Created`/`Updated`/`Unchanged` and audits only real changes; declared schedules cannot be removed by accident |
| Schedules cron cannot express | Quartz simple, calendar-interval and daily-interval triggers, `H` | Fixed intervals (from a start or from the previous completion), start and end, maximum occurrences, `L`, `W`, `#`, `H` | Whole-day intervals keep the wall-clock time across DST |
| Overlap policies | Quartz `Skip`, `BufferOne`, `CancelPrevious`, `AllowAll` | The same four, applied per recurring job, one Running job enforced by the storage | |
| Misfire threshold | Quartz, global and per trigger | Global | |
| Calendars | Quartz's six kinds, TickerQ business calendars | Days of week, yearly dates, exact dates, daily windows across midnight, holiday providers, exceptions; skip or postpone; for recurring, one-time and delayed jobs | Previews apply calendars; an hourly job blocked overnight runs once in the morning |
| Schedules from configuration | Quartz JSON/XML | `cronlyn.AddRecurringJobs(section)`, each entry switchable off | Same vocabulary as the C# record and the MCP/HTTP JSON |

## Concepts

**A recurring job is one schedule of a job type, with its own name.** Hangfire's model, under the name Cronlyn already uses. A job type (`[CronlynJob("sync-customer")]`) has zero, one or many recurring jobs (`sync-customer-42`, `sync-customer-43`). The name is unique across job types. The schedule declared with `job.RunOn(...)` is the recurring job named after the job, as today, so occurrence keys (`{name}@{utc}`) and the `RecurringJobName` column of executions keep their values: an upgrade never creates a second execution for an occurrence.

| Source | Created by | Removed by |
| --- | --- | --- |
| `Code` | `job.RunOn(...)` at startup | Deleting the declaration: the next start of a node that registers the job type removes it |
| `Configuration` | `cronlyn.AddRecurringJobs(section)` at startup | Deleting the entry or `Enabled: false`: the next start of a node that read that section removes it |
| `Runtime` | `AddOrUpdateRecurringAsync`, MCP `schedule_job`, HTTP `PUT`, dashboard | `RemoveRecurringAsync` only (never at startup) |

A declared recurring job can still be changed at runtime (kept until the declaration changes, as today), paused or triggered, but `RemoveRecurringAsync` refuses it with `CRN-RECURRING-DECLARED`: the next start would bring it back.

## Public API (added or changed by SCHEDULING)

```csharp
namespace Cronlyn;

// The "when" of a recurring job: one value type for code, runtime, configuration, MCP and HTTP JSON.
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
}

public enum OverlapPolicy { Skip, Allow, BufferOne, CancelPrevious }  // BufferOne and CancelPrevious are new

public sealed record RecurringJob   // public read model (breaking: Cron, TimeZone, CodeCron, CodeTimeZone removed)
{
    public required string Name { get; init; }
    public required string JobName { get; init; }
    public required RecurringSchedule Schedule { get; init; }
    public string? Payload { get; init; }             // JSON
    public RecurringJobSource Source { get; init; }
    public bool IsPaused { get; init; }
    public string? PauseReason { get; init; }         // PauseReason, PausedBy, PausedAt: OPS's pause reason, on the row, cleared on resume
    public string? PausedBy { get; init; }
    public DateTimeOffset? PausedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastOccurrence { get; init; }
    public DateTimeOffset? NextDueAt { get; init; }   // null once ended (EndAt passed, MaxOccurrences reached)
    public int OccurrenceCount { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public string? UpdatedBy { get; init; }
}

public enum RecurringJobSource { Code, Configuration, Runtime }
public enum RecurringJobChange { Created, Updated, Unchanged }

public interface IJobScheduler
{
    Task<RecurringJobChange> AddOrUpdateRecurringAsync<TJob>(string recurringJobName, RecurringSchedule schedule, object? payload = null,
        CancellationToken cancellationToken = default) where TJob : class;
    Task<RecurringJobChange> AddOrUpdateRecurringAsync(string recurringJobName, string jobName, RecurringSchedule schedule,
        JsonElement? payload = null, CancellationToken cancellationToken = default);
    Task<bool> RemoveRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default);
    Task<RecurringJob?> GetRecurringJobAsync(string recurringJobName, CancellationToken cancellationToken = default);
    Task<Page<RecurringJob>> QueryRecurringJobsAsync(string? jobName = null, string? cursor = null, int limit = 50,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string recurringJobName, string jobName, RecurringSchedule schedule,
        int count = 5, CancellationToken cancellationToken = default);   // preview of a schedule not stored yet
    Task<JobId> ScheduleAsync<TJob>(TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob;                                        // review #17
    Task<JobId> ScheduleAsync<TJob>(DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob;

    // the parameter becomes recurringJobName (review #20); unknown names throw CRN-NOT-FOUND
    Task PauseRecurringAsync(string recurringJobName, /* OPS: string? reason = null, */ CancellationToken cancellationToken = default);
    Task ResumeRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default);
    Task<JobId> TriggerRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string recurringJobName, int count = 5, CancellationToken cancellationToken = default);
    Task<BackfillResult> BackfillAsync(string recurringJobName, DateTimeOffset first, DateTimeOffset last, bool dryRun = false,
        CancellationToken cancellationToken = default);
    // removed (review #6, FOUNDATION): ScheduleRecurringAsync, UpdateRecurringAsync
}

public sealed class EnqueueOptions
{
    public string? SkipOn { get; init; }              // stored Skipped if due at a time the calendar blocks
    public string? PostponeOn { get; init; }          // due at the next instant the calendar allows
}

public class JobBuilder
{
    public MisfirePolicy Misfire { get; set; } = MisfirePolicy.RunOnce;  // review #16 (property, replaces Misfire(...))
    public OverlapPolicy Overlap { get; set; } = OverlapPolicy.Skip;     // unchanged; applies per recurring job of the job type
}

public sealed class JobBuilder<TPayload> : JobBuilder
{
    public JobBuilder<TPayload> RunOn(string cron, string? timeZone = null, TPayload? payload = default);   // existing
    public JobBuilder<TPayload> RunOn(RecurringSchedule schedule, string? recurringJobName = null, TPayload? payload = default);
}

public static class JobBuilderExtensions   // review #3; FOUNDATION moves RateLimit, RequireRole, RequireSuccessWithin, SkipOn here
{
    public static T RunOn<T>(this T job, string cron, string? timeZone = null) where T : JobBuilder;
    public static T RunOn<T>(this T job, RecurringSchedule schedule, string? recurringJobName = null) where T : JobBuilder;
    public static T PostponeOn<T>(this T job, string calendar) where T : JobBuilder;
}

public sealed class CronlynBuilder
{
    public TimeSpan MisfireThreshold { get; set; } = TimeSpan.FromMinutes(1);
    public CronlynBuilder AddCalendar(string name, IEnumerable<DateOnly> dates);           // existing: shortcut for c => c.On(dates)
    public CronlynBuilder AddCalendar(string name, Action<CalendarBuilder> configure);
    public CronlynBuilder AddRecurringJobs(IConfiguration configuration);
}

public sealed class CalendarBuilder   // every method but Except adds blocked times
{
    public CalendarBuilder InTimeZone(string timeZone);
    public CalendarBuilder On(params DayOfWeek[] days);
    public CalendarBuilder On(params DateOnly[] dates);
    public CalendarBuilder EveryYearOn(int month, int day);
    public CalendarBuilder Between(TimeOnly from, TimeOnly to);    // daily [from, to); crosses midnight when to < from; to == from fails the start
    public CalendarBuilder Holidays(Func<IServiceProvider, IHolidayProvider> provider);
    public CalendarBuilder Except(params DateOnly[] dates);        // never blocked, whatever the rules above (a working Saturday)
}

public interface IHolidayProvider
{
    ValueTask<IReadOnlyCollection<DateOnly>> GetHolidaysAsync(int year, CancellationToken cancellationToken);
}

public sealed record ScheduleParseResult { /* existing */ public required RecurringSchedule Schedule { get; init; } }  // Cron null for an interval
public interface IScheduleParser { /* existing */ string Describe(RecurringSchedule schedule); }

public enum CronlynAction { /* existing, plus OPS's Update */ Unschedule }   // remove a recurring job; jobs:write; RequireApproval accepts it
public sealed record JobTarget { /* existing */ public string? RecurringJobName { get; init; } }
public enum DiagnosisCheck { /* existing; Holiday renamed */ CalendarSkipped, Postponed, Ended }
```

## Entry points

Several schedules declared in code; the first keeps the job name:

```csharp
cronlyn.AddSyncCustomerJob(job => job
    .RunOn("0 2 * * *", "Europe/Brussels", new SyncCustomerPayload(1))
    .RunOn(new RecurringSchedule { Interval = TimeSpan.FromMinutes(45) }, "sync-customer-us", new SyncCustomerPayload(2)));
```

At runtime, one per customer:

```csharp
RecurringJobChange change = await jobs.AddOrUpdateRecurringAsync<SyncCustomer>(
    "sync-customer-42",
    new RecurringSchedule { Cron = "0 6 * * 1-5", TimeZone = "Europe/Brussels", SkipOn = "be-holidays" },
    new SyncCustomerPayload(42));
Page<RecurringJob> page = await jobs.QueryRecurringJobsAsync("sync-customer");
await jobs.RemoveRecurringAsync("sync-customer-42");
```

Schedules cron cannot express:

```csharp
var every45 = new RecurringSchedule { Interval = TimeSpan.FromMinutes(45) };
var afterEachRun = new RecurringSchedule { Interval = TimeSpan.FromMinutes(10), AfterCompletion = true };
var biweekly = new RecurringSchedule { Interval = TimeSpan.FromDays(14), StartAt = new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.FromHours(1)), TimeZone = "Europe/Brussels" };
var campaign = new RecurringSchedule { Cron = "0 9 * * *", EndAt = new DateTimeOffset(2027, 1, 31, 23, 59, 59, TimeSpan.Zero), MaxOccurrences = 10 };
var secondMonday = new RecurringSchedule { Cron = "0 8 * * 1#2" };
var spread = new RecurringSchedule { Cron = "H H(0-5) * * *" };
```

Calendars, for recurring and one-off jobs:

```csharp
cronlyn.AddCalendar("be-holidays", calendar => calendar
    .EveryYearOn(12, 25).EveryYearOn(1, 1)
    .Holidays(services => services.GetRequiredService<BelgianHolidays>()));
cronlyn.AddCalendar("weekends", calendar => calendar
    .On(DayOfWeek.Saturday, DayOfWeek.Sunday)
    .Except(new DateOnly(2026, 12, 19)));                          // a working Saturday
cronlyn.AddCalendar("outside-business-hours", calendar => calendar
    .InTimeZone("Europe/Brussels")
    .On(DayOfWeek.Saturday, DayOfWeek.Sunday)
    .Between(new TimeOnly(18, 0), new TimeOnly(8, 0)));
cronlyn.AddSendSmsJob(job => job.PostponeOn("outside-business-hours").SkipOn("be-holidays"));
await jobs.EnqueueAsync<SendSms>(payload, new EnqueueOptions { PostponeOn = "outside-business-hours" });
```

Policies and threshold:

```csharp
cronlyn.MisfireThreshold = TimeSpan.FromMinutes(5);
cronlyn.AddHourlySyncJob(job =>
{
    job.Overlap = OverlapPolicy.BufferOne;
    job.Misfire = MisfirePolicy.RunAll;
    job.RunOn("0 * * * *");
});
```

From configuration:

```csharp
cronlyn.AddRecurringJobs(builder.Configuration.GetSection("Cronlyn:RecurringJobs"));
```

```json
{ "Cronlyn": { "RecurringJobs": {
  "sync-customer-eu": { "Job": "sync-customer", "Cron": "0 2 * * *", "TimeZone": "Europe/Brussels", "Payload": "{\"customerId\":1}", "SkipOn": "be-holidays" },
  "cleanup": { "Job": "cleanup", "Interval": "00:45:00", "Enabled": false } } } }
```

## Semantics

### Names

- `^[A-Za-z0-9][A-Za-z0-9._:@-]{0,199}$`, checked with a `[GeneratedRegex]`, compared ordinally, safe in URLs (`PUT /v1/recurring-jobs/{name}`) and Redis keys. Anything else is `CRN-SCHED-INVALID`. A job name that does not match cannot declare a schedule with `RunOn(cron)`: the start fails with the same message (no shipped job name is affected; the generator's naming rule is narrower).
- Unique across job types. `AddOrUpdateRecurringAsync` with a name that belongs to another job type is refused with `CRN-RECURRING-CONFLICT` (HTTP 409): the payload type and the permission rules differ.
- Two declarations with the same name fail the start, naming it.
- `GetRecurringJobAsync` returns null for an unknown name, `RemoveRecurringAsync` returns false, every other member throws `CRN-NOT-FOUND`.

### Idempotent `AddOrUpdateRecurringAsync`

- Replaces every field of the definition, schedule and payload (review #6: a null time zone means UTC, a new payload is never dropped).
- Validated before anything is stored: `CRN-SCHED-INVALID` (the message names the field), the payload check of `EnqueueAsync`, calendars registered on this node.
- `Unchanged` (same schedule, same payload; pause state and reason are not compared) writes nothing, adds no audit entry and keeps `UpdatedAt`. `Created` is audited as `schedule-recurring`, `Updated` as `update-schedule`, with the new definition as arguments.
- Pause state and reason, creation time, occurrence count and history are kept.
- **Cursor.** A change of the timing (`Cron`, `Interval`, `AfterCompletion`, `TimeZone`, `StartAt`) restarts the schedule at the change: the first occurrence under the new timing is strictly after the change, nothing between the last occurrence and the change is caught up, and the occurrence count restarts at 0. Any other change keeps the cursor. This fixes a 0.1 bug (changing `0 2 * * *` to `0 3 * * *` at 10:00 after the 02:00 run made 03:00 a misfire that `RunOnce` ran at once); a scenario covers it.
- On a declared recurring job: allowed and kept across restarts until the declaration changes (a fingerprint of the declared schedule and payload replaces `CodeCron`/`CodeTimeZone`). Its source stays `Code` or `Configuration`.

### Occurrences in flight

An execution keeps what it was created with. Updating, pausing or removing a recurring job never touches executions already created; removing keeps their history (`RecurringJobName` stays). The docs show how to cancel them. The one exception is `CancelPrevious`.

### Multi-node consistency

- Every definition change is one compare-and-set per name on (`Revision`, `LastOccurrence`), `Revision` being internal; the core reads, computes, writes and retries on a conflict. No provider computes a schedule.
- **Claim the occurrence, then build it (EVENTS decision).** For each occurrence a node first wins the advance: a compare-and-set on (`Revision`, `LastOccurrence`) that sets `LastOccurrence`, `NextDueAt` and a pending marker (`PendingOccurrence` = the occurrence, `PendingSince` = now) and does not bump the revision. Only the winner builds the job and runs the enqueue path (enqueue filters, calendars, overlap check), so filters run once per occurrence across nodes. A loser, or a node whose read was overtaken by an edit, does nothing and recomputes at the next poll.
- **Insert and clear in one call.** The winner inserts the job with `NewJob.PendingOccurrenceOf = name`: the storage inserts it (still idempotent on the `{name}@{utc}` occurrence key) and clears the marker if it still names that occurrence, atomically (one transaction in EF Core, the same Lua script in Redis, which keeps both under the `{cronlyn}` slot; under the lock in memory). A skipped occurrence (overlap, calendar) is inserted as `Skipped` the same way. So a set marker means the occurrence has no execution yet.
- **A node that crashes between the two.** The due query also returns recurring jobs whose marker is older than 1 minute (`PendingSince <= now - 1 min`). A node takes such a job over with a compare-and-set on `PendingSince` (one winner), then runs the enqueue path for that occurrence and inserts it as above. The occurrence key keeps the insert single even if the first node was only slow. Misfire policies do not apply to it: the occurrence was claimed in time. Filters run a second time only for an occurrence whose node died after the claim and before the insert.
- **One occurrence per claim.** A `RunAll` catch-up of 3 occurrences is 3 claims and 3 inserts, each with its own marker, so a crash loses none.
- The loop reads only due recurring jobs (`NextDueAt <= now`, not paused, job type registered on that node): 10,000 per-customer schedules cost one indexed query per poll.
- **No starvation.** A recurring job that cannot advance (a holiday provider that throws, a calendar this node does not know) gets `NextDueAt = now + 1 minute` with its `LastOccurrence` unchanged, through the same advance call, and a warning is logged. The due query stays ordered by `NextDueAt`, so it never blocks the jobs behind it. Redis keeps one due sorted set per job name, so a node never reads due jobs of types it does not register.

### Schedule kinds

- Exactly one of `Cron` and `Interval`. `AfterCompletion` needs `Interval`. `EndAt` after `StartAt`. `MaxOccurrences` at least 1. `Interval` at least 1 second. Otherwise `CRN-SCHED-INVALID`, naming the field.
- **Cron extras.** Cronos already parses `L`, `LW`, `15W`, `5L` and `MON#2`: documented, tested, accepted by `CRN010`. **`H`**: a value of the field's range from FNV-1a (32 bits) over the UTF-8 bytes of `{recurringJobName}/{position}` (position of the field in the expression, from 0), `min + hash % (max - min + 1)`; never `string.GetHashCode`. Forms: `H`, `H/n`, `H(a-b)`, `H(a-b)/n`; 1 to 28 in day of month. Expanded before Cronos parses the expression; previews show the real times.
- **Fixed interval.** Occurrences at `anchor + k × Interval`, `anchor = StartAt`, else the recurring job's creation (first occurrence one interval later, strictly after creation). A past `StartAt` keeps its slots and missed slots before the creation are not caught up. Whole-day intervals step the local date in the time zone and keep the local time, with the cron DST rules; shorter ones are elapsed time.
- **From completion.** The next occurrence is `Interval` after the previous run of this recurring job reached a final state (a triggered run included; retries are not final). Never more than one waiting: overlap and misfire policies do not apply; after downtime it runs once. Without a completion hook: when due, the loop looks at the latest execution; if it is waiting or running, `NextDueAt` moves one interval on; if it finished at `F`, the next occurrence is due at `F + Interval` (each check after `F` lands before `F + Interval`, so it is never late). Previews show only the next one, once known. Backfill refuses it (`CRN-SCHED-INVALID`).
- **Start, end, maximum.** No occurrence before `StartAt` or after `EndAt` (both inclusive). `MaxOccurrences` counts occurrences that got an execution, overlap skips (and EVENTS veto skips) included; calendar skips, dropped misfires, triggers and backfills do not count. Once ended, `NextDueAt` is null; the job stays listed until removed; raising `EndAt` or `MaxOccurrences` revives it.

### Overlap policies

`job.Overlap` applies per recurring job: customer 42's run never skips customer 43's. Job-wide exclusion stays `MaxConcurrency = 1`.

| Policy | Occurrence due while the previous run of the same recurring job is running |
| --- | --- |
| `Skip` (default) | Recorded `Skipped`, as today |
| `Allow` | Runs alongside |
| `BufferOne` | Waits and starts when the previous run ends; if one is already waiting, the new one is `Skipped` |
| `CancelPrevious` | Previous executions of the recurring job are cancelled (a waiting one never runs, a running one has its token signalled); the new one starts once the running one has stopped |

**One Running per recurring job, enforced by the storage.** For `BufferOne` and `CancelPrevious`, the claim makes a job `Running` only if no other job of the same recurring job is `Running`, atomically, whatever the path that put two jobs in the queue (a crashed run requeued next to the buffered one, `RunAll` catch-ups). Triggers and backfills are stored without a policy (`Overlap = null`) and run alongside, as manual actions do today. A job that ignores its token delays the next `CancelPrevious` run until it ends.

### Misfire threshold

Global only: `cronlyn.MisfireThreshold`, default 1 minute, positive. The loop, the `Misfired` diagnosis and the health check use it.

### Calendars

- **A calendar lists the times a job does not run.** A job refers to it with `SkipOn` (a blocked execution is recorded `Skipped`) or `PostponeOn` (it is due at the next allowed instant). The calendar has no polarity, so `be-holidays` serves both.
- Rules: days of week, exact dates, dates every year, daily windows (`Between(18:00, 08:00)` crosses midnight; `[from, to)`; `to == from` fails the start), holiday providers. `Except(dates)` lists dates never blocked, whatever the rules (a working Saturday). No references between calendars: no cycles, no inherited zones.
- **Time zone**: the calendar's (`InTimeZone`), else the recurring job's, else UTC.
- **Where they apply**: job-level (`job.SkipOn`, `job.PostponeOn`: every execution of the job type), recurring job (`RecurringSchedule.SkipOn`, `PostponeOn`) and one call (`EnqueueOptions`). All apply together; a skip wins.
- **Validation**: startup checks only the declarations in code and configuration (an unknown calendar there fails the start). `AddOrUpdateRecurringAsync` and `EnqueueOptions` refuse an unknown calendar with `CRN-SCHED-INVALID`. A stored recurring job that names a calendar this node does not know (deleted, or a rolling deploy) is left alone with a warning, pushed 1 minute on each poll; it never fails the start.
- **Postponing** looks for the first instant no calendar of the execution blocks (skip calendars included), at most 366 days ahead; beyond, the execution is `Skipped` (`no time allowed by calendar 'x' within 366 days`). A target that falls in a DST gap moves to the first valid instant after it. The moved execution keeps its occurrence key; its metadata has `cronlyn.postponed_from` and `cronlyn.postpone_reason`.
- **Recurring jobs do not pile up**: a blocked occurrence is postponed only if it lands before the recurring job's next allowed occurrence; otherwise it is skipped. An hourly job blocked 18:00-08:00 runs once at 08:00; a payroll on Saturday the 25th runs on Monday the 27th.
- **Retries** are postponed out of blocked times, whatever the policy.
- **One-off jobs** are evaluated when they are enqueued (`DueAt` is the postponed time).
- **Holiday providers** are asked per year. Answers are remembered per (calendar, year) for one scheduler cycle or one enqueue call, so 10,000 jobs on `be-holidays` due at 06:00 make one call. A provider that throws pushes the recurring job 1 minute on (logged); for a one-off job the exception reaches the caller.
- **Skip reasons**: `holiday 2026-12-25` (job dates), `holiday 2026-12-25 in calendar 'be-holidays'` (dates, yearly dates, providers), `Saturday in calendar 'weekends'`, `18:00-08:00 in calendar 'outside-business-hours'`.
- **Previews** apply the calendars of the recurring job and of its job type.

### Configuration

- `cronlyn.AddRecurringJobs(configuration)`: each child section is a recurring job named by its key. Keys: `Job` (required), the `RecurringSchedule` properties (`Cron`, `Interval`, `AfterCompletion`, `TimeZone`, `StartAt`, `EndAt`, `MaxOccurrences`, `SkipOn`, `PostponeOn`), `Payload` (a JSON string, so numbers and booleans keep their type), `Enabled` (default `true`).
- `Enabled: false` makes the entry not declared, removed at the next start of a node that read the section.
- Read at startup only, with `IConfiguration` indexers: no binder, no reflection, NativeAOT-safe. An invalid entry fails the start with the key path.

### Startup

1. Validate calendars and declarations (the start fails on an error).
2. Seed every declared recurring job: insert, or overwrite when its fingerprint changed, else keep the runtime state.
3. Not in client mode, remove:
   - `Code` rows of job types registered on this node and no longer declared;
   - `Configuration` rows, only if this node called `AddRecurringJobs` and its section exists, that the section no longer declares (a configuration source that failed to load removes nothing);
   Each removal is audited as `remove-recurring` by `startup:<node name>`. `Runtime` rows are never removed at startup: today's rule (remove every row whose job type this node does not register) would delete other nodes' runtime jobs on a node that registers only some job types. A row whose job type no node registers stays listed, never runs (the due query filters by registered job types) and is removed with `RemoveRecurringAsync`; the dashboard labels it "job type not registered".
4. Compute `NextDueAt` for rows that have none and are neither paused nor ended (rows migrated from 0.1).

**Rolling deploys.** An old node restarting during a rollout re-seeds what it declares; a new node removes what it no longer declares at its next start. The docs say to finish a rollout before relying on a removal.

**Behaviour change.** Today a job whose `RunOn` is deleted but whose class stays keeps running forever. With 0.2 it is removed at the next start.

### Migrating 0.1 data

- Recurring rows keep `Name`; `JobName` = `Name`; `Cron` and `TimeZone` become the `Schedule` JSON; `Revision` 1; `Source` `Code` when `CodeCron` is set, else `Runtime`; `NextDueAt` computed at startup.
- **Fingerprint shim** (remove in 0.3): the migration writes `SeedFingerprint = "0.1:{CodeCron}|{CodeTimeZone}"`. At seeding, a row with that marker whose cron and time zone equal the declaration keeps its current schedule (an operator's 0.1 edit survives) and gets the real fingerprint; otherwise the declaration wins, as for any changed declaration.
- Executions: nothing changes (`RecurringJobName` keeps its values).

### Natural-language schedules

`ScheduleParseResult.Schedule` is what callers apply; `Cron` stays (null for an interval). New local rules: intervals cron cannot express (`every 45 minutes`, `every 90 minutes`, `every 7 seconds`, `every 5 hours`, `every 24 hours`), whole-day intervals with a start (`every 3 days at 09:00`, `every 2 weeks on Monday at 09:00`), `#`, `L` and `5L` phrases. Intervals cron can express keep their cron. **A parse result with a `StartAt` is computed at parse time**: it is meant to be stored once (MCP, dashboard, `AddOrUpdateRecurringAsync`), not passed to `RunOn` at every start, where it would change the fingerprint and restart the cadence at each restart. The docs say so.

### MCP `schedule_job`

```text
schedule_job(jobName, payload?, recurringJobName?, schedule?, runAt?, delaySeconds?, skipOn?, postponeOn?, dryRun?, approvalRequestId?)
```

- `schedule` is the `RecurringSchedule` JSON (`cron`, `interval`, `afterCompletion`, `timeZone`, `startAt`, `endAt`, `maxOccurrences`, `skipOn`, `postponeOn`); it replaces `cron` and `timeZone`. Unknown members are refused (`CRN-INVALID-REQUEST`, FOUNDATION).
- `recurringJobName` defaults to the job name. The call is `AddOrUpdateRecurringAsync`; the result says `created`, `updated` or `unchanged`.
- `skipOn` and `postponeOn` apply to a one-off call; for a recurring one they go in `schedule`.
- `dryRun` returns the validation result and the next 5 occurrences with calendars applied.
- Create is `Schedule`, update is `ChangeSchedule`, both `jobs:write`; rules see `JobTarget.RecurringJobName`.
- OPS adds `list_recurring_jobs` (showing `schedule`) and `remove_recurring_job` (`Unschedule`, dry run, approval), and HTTP `PUT /v1/recurring-jobs/{name}` with body `{jobName, schedule, payload}` (201 created, 200 otherwise) and `DELETE`, all calling the members above.

### Permissions and audit

| Call | `CronlynAction` | Permission | Audit action |
| --- | --- | --- | --- |
| `AddOrUpdateRecurringAsync`, created | `Schedule` | `jobs:write` | `schedule-recurring` |
| `AddOrUpdateRecurringAsync`, updated | `ChangeSchedule` | `jobs:write` | `update-schedule` |
| `AddOrUpdateRecurringAsync`, unchanged | `ChangeSchedule` | `jobs:write` | none |
| `RemoveRecurringAsync` | `Unschedule` | `jobs:write` | `remove-recurring` |
| Startup removal | | | `remove-recurring` by `startup:<node>` |
| Pause, resume, trigger, backfill | unchanged | `jobs:write` | unchanged, target = name |

Calls from code are not permission-checked (as today); the dashboard, MCP and HTTP surfaces check before calling.

### Diagnosis

`DiagnoseAsync(jobName)` looks at every recurring job of the job type; each finding about one names it. `Holiday` becomes `CalendarSkipped`; `Postponed` and `Ended` are new.

## Storage changes (internal SPI)

Every provider (in-memory, EF Core, Redis, a future MongoDB) implements them; `tests/Cronlyn.Storage.Tests` gets a case per rule.

| Member | Semantics |
| --- | --- |
| `GetRecurringJobAsync(string name)` | Unchanged |
| `QueryRecurringJobsAsync(string? jobName, string? cursor, int limit)` | A page ordered by `Name` (ordinal), filtered by `JobName`; opaque cursor stable under inserts. Replaces `GetRecurringJobsAsync` |
| `GetDueRecurringJobsAsync(DateTimeOffset now, DateTimeOffset staleBefore, IReadOnlyCollection<string> jobNames, int limit)` | `JobName` in `jobNames`, and either not paused with `NextDueAt <= now`, or `PendingSince <= staleBefore` (an occurrence claimed by a node that did not insert it; returned even when paused, since it was claimed before the pause). Ordered by the earlier of the two, then `Name`. Indexes on (`IsPaused`, `NextDueAt`) and `PendingSince`; Redis: one due sorted set per job name, and one pending sorted set |
| `SaveRecurringJobAsync(RecurringJobWrite write)` | **Atomic per name.** `ExpectedRevision = 0`: inserts with `Revision = 1` if absent, else false. Otherwise replaces every field and sets `Revision = ExpectedRevision + 1`, only if the stored `Revision` and `LastOccurrence` equal the expected ones; else false and nothing changes. Seeding, upserts, pause, resume |
| `TryAdvanceRecurringJobAsync(RecurringJobAdvance advance)` | **Atomic.** Sets `LastOccurrence`, `NextDueAt`, `PendingOccurrence`, `PendingSince`, adds `OccurrencesAdded`, only if `Revision`, `LastOccurrence` and `PendingSince` equal the expected ones. Does not change `Revision`. The claim of an occurrence (marker set), the takeover of a stale marker (`PendingSince` moved to now), and the push of a stuck job (`LastOccurrence` unchanged, `NextDueAt = now + 1 min`, no marker) |
| `RemoveRecurringJobAsync(string name, long? expectedRevision)` | **Atomic.** Deletes it (at that revision when set). False when nothing was deleted. Executions untouched |

Removed: `SeedRecurringJobAsync`, `GetRecurringJobsAsync`, `UpdateRecurringJobAsync`, `RemoveRecurringJobsExceptAsync`, `RecurringJobSeed`, `RecurringJobUpdate`. New internal records:

```csharp
internal sealed record RecurringJobWrite
{
    public required RecurringJob Job { get; init; }                 // the whole new row
    public required long ExpectedRevision { get; init; }            // 0: insert
    public DateTimeOffset? ExpectedLastOccurrence { get; init; }
}

internal sealed record RecurringJobAdvance
{
    public required string Name { get; init; }
    public required long ExpectedRevision { get; init; }
    public DateTimeOffset? ExpectedLastOccurrence { get; init; }
    public DateTimeOffset? ExpectedPendingSince { get; init; }
    public DateTimeOffset? LastOccurrence { get; init; }
    public DateTimeOffset? NextDueAt { get; init; }
    public DateTimeOffset? PendingOccurrence { get; init; }        // the occurrence claimed, not inserted yet
    public DateTimeOffset? PendingSince { get; init; }
    public int OccurrencesAdded { get; init; }
}
```

Stored row: `Name` (key), `JobName`, `Schedule` (one JSON text column, written by the core's source-generated serializer), `Payload`, `Source`, `SeedFingerprint`, `IsPaused`, `PauseReason`, `PausedBy`, `PausedAt`, `CreatedAt`, `LastOccurrence`, `NextDueAt`, `PendingOccurrence`, `PendingSince`, `OccurrenceCount`, `Revision`, `UpdatedAt`, `UpdatedBy`. `SaveRecurringJobAsync` keeps the marker (an edit never drops a claimed occurrence).

Jobs:

| Change | Semantics |
| --- | --- |
| `NewJob.SkipIfRecurringJobRunning` (bool) replaced by a stored `NewJob.Overlap` (`OverlapPolicy?`) | `EnqueueAsync`, atomic, after the occurrence-key check. `Skip`: inserted `Skipped` when another job with the same `RecurringJobName` is `Running`. `BufferOne`: inserted `Skipped` when another is `Running` and another not yet started with `Overlap = BufferOne` exists. `CancelPrevious`: the others that are `Scheduled` or `Enqueued` become `Cancelled`, the `Running` ones get `CancelRequested`, then the job is inserted. `Allow` or null: no check |
| `NewJob.PendingOccurrenceOf` (`string?`, new) | `EnqueueAsync`, atomic with the insert: clears `PendingOccurrence` and `PendingSince` of that recurring job when `PendingOccurrence` equals the job's occurrence. Also when the occurrence key already exists (nothing inserted). Contract test: insert and clear in one call; a crash simulated between claim and insert leaves the marker, and the takeover inserts once |
| Claim (`TryAcquireAsync`, `AcquireBatchAsync`) | A job with `Overlap` `BufferOne` or `CancelPrevious` becomes `Running` only if no other job with the same `RecurringJobName` is `Running`, atomically across nodes and within one batch. In-memory: under its lock. Redis: the claim script refuses the job while `running:rec:{name}` is not empty. EF Core: the claim takes the recurring job's row `recurring/{name}` in the `locks` table without waiting (as concurrency limits do) and claims the job only if no job of that recurring job is `Running`; one such job per recurring job within a batch. This replaced the filtered unique index first proposed: no provider-specific index or unique-violation handling, same guarantee. Contract test: two concurrent claims of two waiting jobs of one recurring job, exactly one `Running` |

No storage change for calendars, intervals, start/end, maximum, `H` or the threshold: the core computes due times.

## Naming rationale

- **Recurring job** and its **name** for the stored thing: the docs, dashboard, diagnosis, audit and the `RecurringJobName` column already use them; OPS and EVENTS agree.
- **`RecurringSchedule`** for the value: when a recurring job recurs, nothing more.
- **Properties, not factories**: one shape for C#, JSON and configuration; `with` edits it; `RunOn("0 2 * * *")` stays the short path.
- **`AfterCompletion`** over Spring's fixed rate / fixed delay, which .NET developers rarely know.
- **`AddOrUpdateRecurringAsync`** (Hangfire's verb); `RemoveRecurringAsync` over `DeleteRecurringAsync`, because `DeleteAsync` deletes executions and this keeps them.
- **`SkipOn` / `PostponeOn`**: what happens on a blocked time; same names on the builder, the record and `EnqueueOptions`.
- **`JobBuilder` style** (review #16): a single value is a settable property (`Overlap`, `Misfire`); an option that adds or takes several arguments is a generic fluent extension.

## Rejected alternatives

- Ids (rename to `Id`): no behaviour, a column rename on the jobs table in four providers (review #6).
- Per-recurring-job overlap, misfire policy and threshold: no need behind them; three override layers (review #8).
- Calendar references (`Include`, `Except(name)`), days of month: cycles, inherited zones, a failed-start case for little use (review #9).
- Random jitter: breaks previews and occurrence keys. `H` spreads deterministically.
- RRULE: a second expression language; cron extras and whole-day intervals cover the asks.
- Month intervals: `0 9 1 */3 *`.
- A `Reject` policy for blocked one-off jobs: the returned execution is `Skipped` with the reason.
- Runtime-editable calendars with revisions: a table, permissions and an editor; on demand only.
- Live reload of configuration schedules: races other nodes' seeding.
- A configuration `Payload` object: configuration flattens values to strings.
- Calendars at claim time for one-off jobs: the dashboard would show a due time the job will not keep.
- Cancelling waiting executions on pause or removal: silent and surprising.
- `ifRevision` / public `Revision`: HTTP PUT is last write wins in 0.2; `Unchanged` shows in the audit log and `UpdatedAt`.

## Settled questions

Removing needs `jobs:write`; no `ifRevision`; overlap and veto skips count toward `MaxOccurrences`; 0.1 edits are kept (shim); holiday providers per year plus the per-cycle cache; declared jobs can be changed from the dashboard, labelled "until the next deploy that changes the code".

## Conflicts expected with other areas

- **FOUNDATION (OPS, PR A)**: storage internal, `JobFilter`, error codes, `AddSecurity`, generic extensions (`SkipOn` included) land first; SCHEDULING rebases on them.
- **OPS (PR B)**: `PauseReason`/`PausedBy`/`PausedAt` and the `reason` parameter of `PauseRecurringAsync`; `list_recurring_jobs`, `remove_recurring_job`, HTTP `PUT`/`DELETE`; `RequireApproval` accepting `Unschedule`; `schedule_job` arguments change here.
- **EVENTS**: enqueue filters run after the occurrence claim, once per occurrence; `RecurringJobName` on events and `EnqueueContext`; veto skips count toward `MaxOccurrences`; the fixed global threshold; skip reasons say "calendar" for calendar rules.
- **Dashboard**: `RecurringJob` without `Cron`/`TimeZone` (use `Schedule`); several recurring jobs per job type; ended and postponed states; "change schedule" calls `AddOrUpdateRecurringAsync` with the current payload.
- **AUTH**: `JobTarget.RecurringJobName`, `CronlynAction.Unschedule`.
- **Execution, diagnosis, observability**: `CalendarSkipped`, `Postponed`, `Ended`; retries postponed by calendars; the claim rule.
- **GEN**: `CRN010` accepts `H`, `L`, `W`, `#` and the `Cron` of a `RecurringSchedule` initializer; `CRN031` covers `AddOrUpdateRecurringAsync<TJob>`.
- **Docs samples**: the new C# blocks in `docs/scheduling.md` fail "Keep code samples compilable" until the API exists.
