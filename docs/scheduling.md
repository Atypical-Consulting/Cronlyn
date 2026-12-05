# Scheduling

A job runs in one of four ways: now, later, on a cron schedule, or on demand. All of them go through `IJobScheduler`, which you inject wherever you need it.

## Run now

```csharp
JobId id = await jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(42));
```

The job is stored and runs as soon as a worker is free. `EnqueueAsync` accepts `EnqueueOptions` for an [idempotency key](execution.md#idempotency-keys), a [queue](execution.md#queues-and-priority) or a [time-to-live](execution.md#time-to-live).

The payload parameter is an `object`, because C# cannot infer the payload type from `TJob`. The build still checks it: a payload that does not match the job's payload type fails with `CRN031`, and Cronlyn checks it again at runtime.

## Run later

```csharp
await jobs.ScheduleAsync<SendReminder>(payload, TimeSpan.FromHours(2));
await jobs.ScheduleAsync<SendReminder>(payload, new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.FromHours(1)));
```

The job's state is `Scheduled` until it is due. It never runs before its time.

## Run on a cron schedule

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
- The dashboard and `IJobScheduler.GetNextOccurrencesAsync` list the next occurrences in the schedule's local time.

An invalid expression in code fails the build: `CRN010: Invalid cron expression, hour must be 0-23`.

### Time zones and daylight saving time

Schedules follow the wall clock of their time zone. On the two days a year when the clock changes:

| Day | What happens | Example, a job at 02:30 in `Europe/Brussels` |
| --- | --- | --- |
| Clocks go forward | An occurrence that falls in the missing hour runs at the first valid time after it | 2027-03-28: runs once at 03:00 |
| Clocks go back | An occurrence that falls in the repeated hour runs once, at the first of the two times | 2026-10-25: runs once, at the first 02:30 |

This table applies to schedules at fixed times. A schedule with `*`, a range or a step in its seconds, minutes or hours field runs on elapsed time instead: during the repeated hour it runs in both offsets, so `*/15 * * * *` runs 8 times between 02:00 and 03:00 that day.

### Misfires

An occurrence is misfired when it should have run while no node was up: a node finds it more than 1 minute late. One found up to 1 minute late, for example at 11:01:00 for an 11:00 occurrence, is not misfired and runs normally, whatever the policy. When a node starts again, the job's misfire policy decides how many catch-up executions to create:

| Policy | Catch-up runs | After downtime from 10:05 to 13:05, for a job at minute 0 of every hour |
| --- | --- | --- |
| `Skip` | None | 0 |
| `RunOnce` (default) | One, whatever the number missed | 1 |
| `RunAll` | One per missed occurrence | 3 (11:00, 12:00, 13:00) |

```csharp
cronlyn.AddHourlySyncJob(job => job
    .RunOn("0 * * * *")
    .Misfire(MisfirePolicy.RunAll));
```

Catch-up executions run one after another; the overlap policy does not skip them.

### Overlapping runs

By default, an occurrence that comes due while the previous run of the same recurring job is still running is skipped and recorded as `Skipped`. No second run starts. To allow overlaps, set `job.Overlap = OverlapPolicy.Allow`.

### Holidays and calendars

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddCalendar("be-holidays", [new DateOnly(2026, 12, 25), new DateOnly(2027, 1, 1)]);
    cronlyn.AddNightlyReportJob(job => job
        .RunOn("0 2 * * *", "Europe/Brussels")
        .SkipOn("be-holidays")                    // a shared calendar
        .SkipOn(new DateOnly(2026, 12, 24)));    // or dates of this job only
});
```

A recurring job does not run on the dates it skips. The date is the occurrence's local date in the schedule's time zone: the 02:00 Brussels run of 25 December is skipped, whatever its UTC time. The skipped occurrence is still recorded, as a `Skipped` execution whose metadata `cronlyn.skip_reason` says why (`holiday 2026-12-25 in calendar 'be-holidays'`), shown on its dashboard page. The next occurrence runs as usual. A calendar is shared by every job that names it, and `AddCalendar` called again with the same name adds dates to it. A job that names a calendar never added fails the start of the application, with a message naming the calendar. [Backfills](#backfill-a-past-range) skip the same dates.

### Backfill a past range

```csharp
var preview = await jobs.BackfillAsync("hourly-sync",
    DateTimeOffset.Parse("2026-12-04T05:00:00Z"), DateTimeOffset.Parse("2026-12-04T08:00:00Z"), dryRun: true);
var result = await jobs.BackfillAsync("hourly-sync",
    DateTimeOffset.Parse("2026-12-04T05:00:00Z"), DateTimeOffset.Parse("2026-12-04T08:00:00Z"));
// result.Occurrences: 05:00, 06:00, 07:00, 08:00; result.Created: those that had no execution yet
```

After an outage longer than the [misfire policy](#misfires) covers, or after fixing a bug in a job, `BackfillAsync` creates one execution per occurrence of a recurring job in a past range, both ends included, in its schedule's time zone. Each execution has the occurrence key of its slot, the key a node uses when it creates that occurrence, so an occurrence that already has an execution gets no second one: run the same backfill twice and the second creates nothing. The executions are due now and run like any other, under the job's concurrency and rate limits. The job's [holiday dates](#holidays-and-calendars) are skipped as usual.

The range must end at or before now and hold at most 1000 occurrences; otherwise the call is refused with `CRN-BACKFILL-RANGE` and nothing is created. `dryRun: true` returns the occurrences without creating anything. Each backfill is recorded in the audit log (`backfill`, with the range and how many executions it created). The dashboard's job page has a **Backfill** form with **Preview**, and agents have the MCP tool [`backfill_job`](mcp.md#tools), with a dry run; all three need the `Trigger` permission (`jobs:write`).

## Manage recurring jobs at runtime

A recurring job's id is its job name.

| Call | Effect |
| --- | --- |
| `PauseRecurringAsync("nightly-report", reason: "Waiting for the schema migration")` | No new execution is created until it is resumed. The reason is optional (at most 500 characters) and shown with the pause in the dashboard, MCP, the HTTP API and the diagnosis |
| `ResumeRecurringAsync("nightly-report")` | Occurrences resume from the next one due; those missed while paused are not caught up. The pause reason is cleared |
| `TriggerRecurringAsync("nightly-report")` | An execution starts now; the next scheduled run does not move |
| `UpdateRecurringAsync("nightly-report", cron: "0 3 * * *")` | The new schedule applies from the next occurrence, without a redeploy |

Every change made at runtime is recorded in the audit log, with who made it.

**Code and runtime changes.** The schedule in code seeds the recurring job. A schedule changed at runtime is kept across restarts, until the schedule written in code changes: then the code wins again. This way a deploy never silently undoes an operator's change, and a change in code always takes effect.

**Removed jobs.** At startup, recurring jobs whose job class no longer exists in the code (for example `legacy-export`) are removed from storage. An application in [client mode](storage-and-clustering.md#client-mode) never removes recurring jobs.

## Natural-language schedules

`IScheduleParser` turns plain English into a cron expression and a time zone:

```csharp
ScheduleParseResult result = await parser.ParseAsync("every weekday at 9am Brussels time");
// result.Cron            "0 9 * * 1-5"
// result.TimeZone        "Europe/Brussels"
// result.NextOccurrences the next 5 occurrences, so a person or an agent can confirm
```

- Common phrases are parsed by local rules, with no network and no LLM:

  | Phrase | Cron | Time zone |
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

  An interval must divide its minute, hour or day evenly ("every 20 minutes", "every 6 hours"): cron cannot run "every 45 minutes" (`*/45` runs at :00 and :45), so the rules do not recognize it.
- If `Cronlyn.AI` is installed and an `IChatClient` is configured, unknown phrases fall back to the LLM. The result is the same: a cron expression, a time zone and the next occurrences. The parser never changes a schedule; applying the result is up to the caller.
- An ambiguous phrase such as "twice a month" fails with code `CRN-SCHED-AMBIGUOUS`, and the error proposes at least two precise alternatives.
- Without an LLM, a phrase the rules do not recognize fails with code `CRN-SCHED-UNRECOGNIZED`.

The reverse also works:

```csharp
string text = parser.Describe("0 2 * * 0"); // "Every Sunday at 02:00"
```
