# Design: events, tags, run reports, alerts and scheduling-lag metrics (v0.2.0)

Status: revision 2, after the ponytail review (`review-events.md`) and the coordinator's decisions (`v020-decisions.md`), which win over this file. Nothing here is implemented. It builds on the FOUNDATION (OPS PR A): internal storage, `JobFilter` and `QueryJobsAsync`, `CronlynErrorCodes` renames, generic fluent extensions, `SchedulerHealth`.

Scenarios: `tests/Cronlyn.Specs/Features/LifecycleHooks.feature`, `TagsAndRunReports.feature`, `Alerts.feature`, and new scenarios at the end of `Observability.feature`, `Dashboard.feature` and `MCPServer.feature`. Pages: `docs/execution.md#lifecycle-hooks`, `docs/jobs.md#tags`, `docs/jobs.md#run-report`, `docs/alerts.md`, `docs/observability.md`, `docs/dashboard.md`, `docs/mcp.md`, `docs/security.md`, `docs/reference.md`.

Competitors matched: Hangfire client and state filters, `CaptureCulture`, job parameters and Hangfire.Tags (gaps-hangfire #2, #4); Quartz listeners, scheduling-lag metrics and `JobRunReport` (gaps-quartz #8, #10, #12); TickerQ integrations and monitors (gaps-tickerq #1).

## What changed in revision 2

| Review / decision | Change |
| --- | --- |
| Decisions §1, review 1 | Tags only on `JobFilter.Tags`; `RecurringJobName` stays |
| Decisions §2 | `cronlyn.AddAlerts(...)`, `cronlyn.AddEnqueueFilter<T>()`, `cronlyn.AddEventHandler<T>()`, all with `[DynamicallyAccessedMembers(PublicConstructors)]` |
| Decisions §3 | Every tag error is `CronlynException` `CRN-INVALID-REQUEST`; channel errors at startup too |
| Decisions §5, review 3 | One health model: OPS's `SchedulerHealth` with `HealthItemKind.Failing`, `Slow`, `MissedDeadline`, `NoRecentSuccess` (`Overdue` merged into it). Removed `AlertIncident`, `IncidentKind`, `AlertChannel`, `AlertChannelType`, `Channels`, `GetOpenIncidentsAsync`; `AlertService` keeps `SendTestAsync` only |
| Review 2 | No event stream across nodes in 0.2.0 (OPS drops `GET /v1/events`; clients poll `QueryJobsAsync`) |
| Review 4 | Open state keyed by incident id; `Failing` id from the first dead-lettered execution of the streak; read the state before incrementing; counters expire after 7 days |
| Review 5 | Webhook secrets never in `Activity` tags (posts sent under a non-recorded parent), `AllowAutoRedirect = false`, scenario extended |
| Review 6 | Retries on the sending node only (every 2 minutes, 1 hour); no round counters |
| Review 7 | `RequireSuccessBy(string deadlineCron, string? timeZone, TimeSpan grace)`; the first deadline judged is the first after registration |
| Review 8 | No `Created`, no `Misfired`, no `Occurrence`; `JobId` required; `DueAt` renamed `NextAttemptAt` |
| Review 9, decisions §5 | No `JobContext.SetTag`, no `AttemptCompletion.Tags` |
| Review 10, decisions §5 | A tag the redactor would hide is refused, never stored redacted |
| Review 11 | `EnqueueContext.SetTag` plus read-only `Tags`; no `Services` |
| Review 12 | No `JobBuilder.SuccessDeadline` getter |
| Review 13 | `Failing` checked on the node that records the outcome, `Slow` by a timer on the node that runs the attempt; only the two deadline rules are polled |
| Review 14 | Post timeouts through `TimeProvider` |
| Review 15 | No default `GetBacklogAsync` |
| Review 16, decisions §5 | `Summary` redacted on write; `JobContext.Metrics` getter dropped, `SetMetric` kept |
| Review 19 | Added the scenarios it lists, with exact values |

## 1. The API surface

```csharp
namespace Cronlyn;

// ---------- Lifecycle hooks

public interface IEnqueueFilter
{
    Task OnEnqueueAsync(EnqueueContext context, CancellationToken cancellationToken);   // throw to refuse the job
}

public sealed class EnqueueContext
{
    public string JobName { get; }
    public string? Payload { get; }                        // JSON
    public string Queue { get; }
    public DateTimeOffset DueAt { get; }
    public string? RecurringJobName { get; }               // set for a recurring occurrence
    public string? Tenant { get; set; }
    public IReadOnlyDictionary<string, string> Tags { get; }
    public void SetTag(string key, string value);          // validates at once: CronlynException CRN-INVALID-REQUEST
}

public interface IJobEventHandler
{
    Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken);
}

public enum JobEventKind { Started, Succeeded, RetryScheduled, DeadLettered, Cancelled, Skipped, Expired }

public sealed record JobEvent
{
    public required JobEventKind Kind { get; init; }
    public required JobId JobId { get; init; }
    public required string JobName { get; init; }
    public required DateTimeOffset At { get; init; }
    public string Queue { get; init; } = "default";
    public string? Tenant { get; init; }
    public string? RecurringJobName { get; init; }
    public int Attempt { get; init; }                      // 0 when the job never started
    public AttemptOutcome? Outcome { get; init; }          // events that end an attempt
    public DateTimeOffset? NextAttemptAt { get; init; }    // RetryScheduled
    public string? ExceptionType { get; init; }
    public string? ExceptionMessage { get; init; }         // redacted
    public string? ErrorCode { get; init; }
    public IReadOnlyDictionary<string, string> Tags { get; init; } = ...;
}

// CronlynBuilder
public CronlynBuilder AddEnqueueFilter<[DynamicallyAccessedMembers(PublicConstructors)] TFilter>() where TFilter : class, IEnqueueFilter;
public CronlynBuilder AddEventHandler<[DynamicallyAccessedMembers(PublicConstructors)] THandler>() where THandler : class, IJobEventHandler;

// ---------- Tags
EnqueueOptions.Tags            { get; init; }   // IReadOnlyDictionary<string, string>?
JobExecution.Tags              { get; init; }   // IReadOnlyDictionary<string, string>, empty by default
JobFilter.Tags                 { get; init; }   // IReadOnlyDictionary<string, string>?; the FOUNDATION's type, this field only

// ---------- Run report
JobContext.Summary             { get; set; }    // redacted and cut to 1000 characters when saved
JobContext.SetMetric(string name, double value);
JobAttempt.Summary             { get; }         // read from the attempt's metadata
JobAttempt.Metrics             { get; }         // IReadOnlyDictionary<string, double>

// ---------- Alerts
public CronlynBuilder AddAlerts(Action<CronlynAlertsBuilder> configure);

public sealed class CronlynAlertsBuilder
{
    public CronlynAlertsBuilder AddSlack(string name, string webhookUrl);
    public CronlynAlertsBuilder AddTeams(string name, string webhookUrl);
    public CronlynAlertsBuilder AddWebhook(string name, string url, string? signingSecret = null);
    public IReadOnlyList<string> DefaultChannels { get; set; }   // [] by default
    public Uri? DashboardUrl { get; set; }                       // link in each message; none by default
}

JobBuilder.AlertChannels       { get; set; }    // IReadOnlyList<string>?; null: the default channels; []: none
JobBuilder.FailingAfter        { get; set; }    // int, 1 by default
JobBuilder.SlowAfter           { get; set; }    // TimeSpan?, none by default
public static T RequireSuccessBy<T>(this T job, string deadlineCron, string? timeZone = null, TimeSpan grace = default) where T : JobBuilder;

HealthItemKind.Failing, HealthItemKind.Slow, HealthItemKind.MissedDeadline, HealthItemKind.NoRecentSuccess   // in OPS's enum

public sealed class AlertService
{
    public Task SendTestAsync(string channel, CancellationToken cancellationToken = default);   // audited "send-test-alert"
}

CronlynErrorCodes.AlertFailed = "CRN-ALERT-FAILED";

// ---------- Telemetry names (CronlynTelemetry)
JobsStartDelay = "cronlyn.jobs.start_delay";            // histogram, s
JobsRunning = "cronlyn.jobs.running";                   // up-down counter
JobsMisfired = "cronlyn.jobs.misfired";                 // counter
QueueOldestDueAge = "cronlyn.queue.oldest_due_age";     // gauge, s
StorageDuration = "cronlyn.storage.duration";           // histogram, s
AlertsSent = "cronlyn.alerts.sent";                     // counter
AlertsFailed = "cronlyn.alerts.failed";                 // counter
StorageOperationTag = "cronlyn.storage.operation";
AlertChannelTag = "cronlyn.alert.channel";
```

## 2. Lifecycle hooks

### One hook per moment, none that wraps execution

| Moment | Hook | Can change the job? | Runs in |
| --- | --- | --- | --- |
| Before a job is stored | `IEnqueueFilter` | Yes: tags, tenant, or refuse it by throwing | The DI scope of the creating code |
| Around each attempt | `IJobMiddleware` (shipped) | Yes: skip, fail, wrap | The execution's DI scope |
| After a state change is recorded | `IJobEventHandler` | No | A new DI scope per event, on a background loop |

`IJobMiddleware` stays the only way to wrap an execution. `AddEnqueueFilter` and `AddEventHandler` follow the `Add*` rule of the decisions; `UseMiddleware` is the FOUNDATION's to rename or keep.

### Hooks in use

```csharp
public sealed class CaptureCorrelation(ICorrelationAccessor correlation) : IEnqueueFilter
{
    public Task OnEnqueueAsync(EnqueueContext context, CancellationToken cancellationToken)
    {
        if (correlation.Id is { } id)
        {
            context.SetTag("correlation", id);
        }

        return Task.CompletedTask;
    }
}

public sealed class NotifyOwner(IOwnerNotifier owners) : IJobEventHandler
{
    public Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken)
        => jobEvent.Kind == JobEventKind.DeadLettered
            ? owners.NotifyAsync(jobEvent.JobName, jobEvent.ExceptionMessage, cancellationToken)
            : Task.CompletedTask;
}

cronlyn.AddEnqueueFilter<CaptureCorrelation>();
cronlyn.AddEventHandler<NotifyOwner>();
```

### Enqueue filters

- Run in registration order before every insert of a new job: enqueue, schedule, trigger, the first step of a chain, every fan-out branch, backfill, the dashboard and MCP (through `IJobScheduler`), and recurring occurrences.
- Run before deduplication: a call an idempotency key turns into "return the existing job" runs them too (scenario).
- Not for continuations and compensations (they inherit tags and tenant), nor retries and replays (same job).
- The filter itself is resolved from the creating code's DI scope (constructor injection of `IHttpContextAccessor` or a scoped tenant accessor); `EnqueueContext` has no `Services`.
- `SetTag` validates at once (see Tags), so a bad tag fails in the filter that set it.
- Throwing refuses the job: the exception reaches the caller, nothing is stored. A refused recurring occurrence is stored `Skipped` with `cronlyn.skip_reason` = `vetoed: <message>`.
- **Occurrences (review nit 18, not met as asked).** Today every node tries to insert each occurrence and the occurrence key keeps the first; the compare-and-set comes after the insert. So a filter can run on several nodes for one occurrence, and only the first insert is kept. Filters must be deterministic and free of side effects beyond the context. Running it once would mean advancing the compare-and-set before the insert, which SCHEDULING owns (see §9).

### Events: delivery guarantees

- Raised by the process that made the change, after the storage confirmed it.
- At most once, in process; nothing is stored. Lost if the process stops before handling it.
- One background loop per process, in commit order; handlers in registration order; a new DI scope per handler call.
- An exception is logged (`JobEventHandlerFailed`, warning, exception redacted); the next handler runs; the job is untouched.
- At most 10,000 waiting events; past that, new ones are dropped and `JobEventsDropped` logged at most once a minute with the count (scenario with exact counts).
- `WaitUntilIdleAsync` waits for the loop to be empty.
- No order across processes; `At` and `Attempt` sort them. No stream to other processes in 0.2.0 (review 2): OPS polls `QueryJobsAsync`.

### Which change raises which event

Events are transitions of a job that exists. A job is born in a state (enqueued, scheduled, or skipped for an overlap, a holiday or a refused occurrence) without an event: that removes the event that could describe a rolled-back EF transaction, and the read-back of occurrences.

| Kind | Raised by | When |
| --- | --- | --- |
| `Started` | The claiming node | The claim committed; `Attempt` is the new attempt |
| `Succeeded` | The running node | The success is recorded |
| `RetryScheduled` | The running node | A failed or timed-out attempt is recorded and the next is due at `NextAttemptAt` |
| `DeadLettered` | The running node | The job failed for good (last attempt, `DoNotRetry`, a `CRN-*` failure) |
| `Cancelled` | The caller of `CancelAsync` (not started, `Attempt` 0) or the running node | The cancellation is recorded |
| `Skipped` | The running node | A middleware did not call `next` |
| `Expired` | The node whose expiry pass moved it | The time-to-live ran out (one `GetJobsAsync` for the expired ids, only when a handler is registered) |

Every failed or timed-out attempt raises exactly one of `RetryScheduled` and `DeadLettered`; `Outcome` tells `TimedOut` from `Failed`. Nothing is raised for a promotion, a debounce, a throttled or released attempt, a replay, a delete, or a misfire (counted by `cronlyn.jobs.misfired`).

### Rejected

A durable event log (cost on every provider; alerts and `QueryJobsAsync` cover the needs); handlers inside the state-change transaction (Hangfire `IApplyStateFilter`); one interface or virtual method per event (Quartz `IJobListener`); a pre-start veto (a middleware skips); `Created` and `Misfired` (review 8).

## 3. Tags

```csharp
await jobs.EnqueueAsync<ChargeOrder>(payload, new EnqueueOptions { Tags = new Dictionary<string, string> { ["order"] = "981" } });
var page = await jobs.QueryJobsAsync(new JobFilter { Tags = new Dictionary<string, string> { ["order"] = "981" } });
```

- **One concept.** String key/value pairs, all searchable; a correlation id, a culture, an order number. Private data goes in the payload. `JobExecution.Metadata` stays Cronlyn's own.
- **Set** at enqueue (`EnqueueOptions.Tags`) and by enqueue filters (`EnqueueContext.SetTag`). Not from a running job in 0.2.0 (review 9).
- **Rules.** Key 1 to 64 characters of letters, digits, `.`, `_`, `-`, case-sensitive, `cronlyn.` reserved; value 1 to 200 characters, no control characters; at most 20. A tag whose `key=value` the secret redactor would change is refused. Every violation is `CronlynException` `CRN-INVALID-REQUEST` naming the tag; nothing is stored. Scenarios cover 64/65 and 200/201.
- **Visible to every reader** (`jobs:read`, agents, events). For identifiers, not personal data.
- **Lifetime.** Kept across retries and replays; continuations and compensations inherit them; a debounce replaces the waiting job's tags with the call's (scenario).
- **Search.** `JobFilter.Tags`: every pair, exact, ordinal. Used by `QueryJobsAsync`, the bulk calls, the dashboard (`?tag=order:981`, repeatable), `list_jobs` and `retry_jobs` (`tags` object), and OPS's HTTP API.

Rejected: labels without a value, key-only search, tagging from a running job, storing redacted tags (it breaks search, review 10).

## 4. Run report

```csharp
context.Summary = $"Imported {result.Rows} rows, skipped {result.Skipped}";
context.SetMetric("rows", result.Rows);
```

- Saved with the attempt's outcome, whatever it is. Shown per attempt on the dashboard and returned per attempt by `get_job`.
- `Summary` is redacted and cut to 1000 characters when saved (review 16): every reader gets it ready. Metric names follow the tag key rules, values finite, at most 20; a bad name or value throws `CronlynException` `CRN-INVALID-REQUEST` from `SetMetric`.
- Stored in the attempt's existing metadata (`cronlyn.summary`, `cronlyn.metric.<name>`): no storage change.
- Not exported to OpenTelemetry (cardinality).
- **No "completed but reported failed".** A job that failed throws. Kept `SetMetric` against review nit 20 (decision §5: Quartz parity).

## 5. Alerts

### Package: core

Alerts are in `Cronlyn`: the health rules are there; channels are three JSON shapes over the BCL `HttpClient`, serialized with System.Text.Json source generation (AOT and trim safe); no new dependency. Rejected: `Cronlyn.Alerts`, Slack and Graph SDKs.

### Alerts in use

```csharp
cronlyn.AddAlerts(alerts =>
{
    alerts.AddSlack("ops", builder.Configuration["Alerts:Slack"]!);
    alerts.AddTeams("oncall", builder.Configuration["Alerts:Teams"]!);
    alerts.AddWebhook("pager", builder.Configuration["Alerts:PagerUrl"]!, signingSecret: builder.Configuration["Alerts:PagerSecret"]);
    alerts.DefaultChannels = ["ops"];
    alerts.DashboardUrl = new Uri("https://ops.example.com/cronlyn");
});

cronlyn.AddSyncInvoicesJob(job => job.FailingAfter = 3);
cronlyn.AddImportCatalogJob(job => job.SlowAfter = TimeSpan.FromMinutes(30));
cronlyn.AddImportRatesJob(job =>
{
    job.RequireSuccessBy("0 7 * * 1-5", "Europe/Brussels", grace: TimeSpan.FromMinutes(15));
    job.AlertChannels = ["oncall"];
});
cronlyn.AddHeartbeatJob(job => job.AlertChannels = []);
```

### One model: health items

The four conditions are `HealthItemKind` values of OPS's `SchedulerHealth`. `IJobScheduler.GetHealthAsync`, MCP `get_health`, HTTP `/v1/health`, the dashboard home page and the `cronlyn-job:<name>` check all read the same rules; alerts send a message when an item appears (opened) and when it goes (recovered).

| Kind | Opens when | Recovers when | Declared with | Status |
| --- | --- | --- | --- | --- |
| `Failing` | The last `FailingAfter` finished executions (succeeded or dead-lettered, newest by creation time) are all dead-lettered | An execution succeeds | `job.FailingAfter` (1) | Unhealthy |
| `Slow` | An execution has been running longer than `SlowAfter` | That execution ends | `job.SlowAfter` | Degraded |
| `MissedDeadline` | At an occurrence of `deadlineCron` plus `grace`, in the time zone, no success since the previous occurrence | A success | `RequireSuccessBy(deadlineCron, timeZone, grace)` | Unhealthy |
| `NoRecentSuccess` | The last success is older than the window (OPS's `Overdue`) | A success | `RequireSuccessWithin(window)` | Unhealthy |

- **Deadline cron** (review 7): `"0 7 * * 1-5"` judges weekdays only. The first occurrence judged is the first after the job was first registered, remembered in the storage (`SetValueAsync("alerts", "<job>:registered", ...)` once), so a deploy at 07:10 is not late. The time zone follows DST like `RunOn` (scenario on 2027-03-28).
- **Timeouts** have no rule of their own: they dead-letter into `Failing` (the message says "timed out") or show as `Slow` first.
- **Which jobs alert.** `job.AlertChannels`, else `alerts.DefaultChannels`; `[]` turns alerts off. A job with no channel is not watched for messages (its health items still appear in `GetHealthAsync`). An unregistered channel name fails the start: `CronlynException` `CRN-INVALID-REQUEST` naming the channel and the job.

### When each rule is checked (review 13)

| Kind | Checked | Cost |
| --- | --- | --- |
| `Failing` | On the node that records a dead letter or a success of a job with channels, right after the commit | One query of the job's last `FailingAfter` finished executions, plus one value read |
| `Slow` | A `TimeProvider` timer on the node that runs the attempt, set at `SlowAfter`; recovery on the node that ends the execution | None while nothing is slow; one value read per completion of a job with `SlowAfter` |
| `MissedDeadline`, `NoRecentSuccess` | Every 15 seconds on every node, for the jobs with these rules and channels | One query per rule and job |

A node that stops between recording an outcome and checking it loses that check: `Failing` alerts are at most once, like events. A released execution that was slow recovers when the node that runs it again ends it.

### Deduplication (review 4)

| Kind | Incident id | Open-state key |
| --- | --- | --- |
| `Failing` | `<job>:failing:<id of the first dead-lettered execution of the streak>` | `<job>:failing` (one streak at a time) |
| `Slow` | `<job>:slow:<execution id>` | the incident id |
| `MissedDeadline` | `<job>:deadline:<deadline instant, UTC>` | `<job>:deadline` |
| `NoRecentSuccess` | `<job>:window:<last success time, or never>` | `<job>:window` |

- Dead-lettered jobs are never purged by retention, so the `Failing` id survives a streak longer than 30 days (scenario).
- **Claims are on the open-state key, not the incident id.** Nodes that record dead letters at the same moment can see different executions and compute different `Failing` ids; the incident id only pairs the opened and recovered messages. Each key has a generation counter, `alert:<key>:generation`, the number of times it was closed.
- **Open:** read the open-state value (`GetValueAsync("alerts", key)`); if present, stop. Otherwise read the generation `g` (`IncrementCounterAsync(..., 0, ...)`) and `IncrementCounterAsync("alert:<key>:opened:<g>", 1, now + 7 days)`; only the caller that gets 1 stores the open state and sends.
- **Recover:** read the open state; if absent, stop. Otherwise read `g` and `IncrementCounterAsync("alert:<key>:recovered:<g>", 1, now + 7 days)`; only the caller that gets 1 sends, adds 1 to the generation, then clears the state (a node opening in between still sees it open).
- **Retries (review 6):** the sending node retries a refused post every 2 minutes for 1 hour, then logs `AlertDropped` (error). Each failure logs `AlertNotSent` and counts `cronlyn.alerts.failed`. A post is lost if its node stops first.
- No new storage member: counters and values exist.

### Channels and messages

- Slack incoming webhook: `{"text": ...}`. Teams Workflows webhook: one Adaptive Card. Webhook: `{"event","incidentId","kind","jobName","jobId","openedAt","recoveredAt","message","url","sentAt"}`, signed with `X-Cronlyn-Signature: sha256=<lowercase hex HMAC-SHA256 of the body>` when a `signingSecret` is set. The docs tell receivers to compare in constant time and to reject a stale `sentAt` (it is signed, so this stops replays).
- Each message names the job, the kind, when it opened, the last error (type, redacted message) or the limit passed, and links the job's page when `DashboardUrl` is set.

### HTTP and secrets (review 5, 14)

- One internal `HttpClient` over a `SocketsHttpHandler` with `AllowAutoRedirect = false` (a redirect is a failed post, scenario), `PooledConnectionLifetime` 2 minutes, `Timeout = Infinite`; each post gets `new CancellationTokenSource(TimeSpan.FromSeconds(10), timeProvider)`.
- **No secret in traces.** .NET's `System.Net.Http` span records `url.full`, which redacts the query string but not the path, where Slack and Teams keep their secret. Cronlyn sends every post with `Activity.Current` set to a non-recorded parent context, so ParentBased samplers (OpenTelemetry's default) drop the HTTP client span; the header propagator is off (`ActivityHeadersPropagator = null`). Ceiling: an always-on sampler for `System.Net.Http` would still record it; the docs say so (Q2).
- URLs and signing secrets live in memory only: never stored, logged, shown (the dashboard lists channels by name and type through internals), audited (target = channel name), nor in exception messages (`HttpRequestException` text is cleaned of the URL).
- `SecretRedactor` gains the Slack (`hooks.slack.com/services/...`) and Teams/Power Automate (`*.webhook.office.com/...`) URL patterns.
- HTTPS only; `http://` for `localhost` and loopback only. Otherwise the start fails with `CRN-INVALID-REQUEST`.

### Send a test alert

`AlertService.SendTestAsync("ops")` posts at once from the caller and throws `CRN-ALERT-FAILED` (channel name and HTTP status, or "no answer within 10 seconds") when the channel refuses it; an unknown channel is `CRN-INVALID-REQUEST`. Audited `send-test-alert`, target the channel. The dashboard's Alerts panel has the button (`jobs:write`). No MCP tool.

## 6. Scheduling-lag metrics and storage spans

| Instrument | Type | Meaning | Tags |
| --- | --- | --- | --- |
| `cronlyn.jobs.start_delay` | Histogram, s | Claim time minus due time (0 when on time) | job, queue |
| `cronlyn.jobs.running` | UpDownCounter | Attempts running on this node | job, queue |
| `cronlyn.jobs.misfired` | Counter | Occurrences a misfire policy dropped | job |
| `cronlyn.queue.oldest_due_age` | Gauge, s | How long the oldest `Enqueued` job has been due | job, queue |
| `cronlyn.storage.duration` | Histogram, s | Each storage call | `cronlyn.storage.operation`, `error.type` |
| `cronlyn.alerts.sent` | Counter | Messages a channel accepted | `cronlyn.alert.channel` |
| `cronlyn.alerts.failed` | Counter | Posts refused or unanswered | `cronlyn.alert.channel` |

- `oldest_due_age` is computed when observed from the oldest due time each node reads every 15 seconds (with the depth), so it grows between reads. That read also fixes `cronlyn.queue.depth`, which today misses jobs enqueued with `EnqueueOptions.Queue`.
- Storage spans `cronlyn.storage.<operation>` only under a current `Activity`; the polling loop makes none. One hand-written internal decorator (no `DispatchProxy`).

## 7. Storage changes (internal, every provider)

| Member | Semantics |
| --- | --- |
| `NewJob.Tags` | Stored atomically with the job. With `Debounce`, an updated holder takes the new job's tags. |
| `JobExecution.Tags` | Read with the job everywhere a job is read. |
| `JobFilter.Tags` (in the internal query the FOUNDATION maps `JobFilter` to) | `QueryJobsAsync` and `CountJobsAsync` return only jobs with every pair; same order and cursor contract. |
| `DeleteJobAsync`, `PurgeFinishedJobsAsync` | Also delete the tags. |
| `GetBacklogAsync(ct)` → `IReadOnlyList<QueueBacklog(JobName, Queue, Count, OldestDueAt)>` | The `Enqueued` jobs grouped by job name and queue. Read-only. No default implementation (review 15). |

- **EF Core:** `job_tags (JobId, Key, Value)`, primary key (`JobId`, `Key`), index (`Key`, `Value`, `JobId`); one `EXISTS` per pair. `GetBacklogAsync`: one `GROUP BY` on the `(State, Queue, DueAt, Id)` index. Migration needed.
- **Redis:** a sorted set per pair, `{cronlyn}:jobs:tag:<key>:<value>`, maintained by the enqueue, delete and purge scripts. `GetBacklogAsync`: the enqueue, claim, expire and delete scripts keep a hash of counts per name and queue, and the oldest due time comes from the first member of each name-and-queue ready set (`ZRANGE ... 0 0`): one round trip per pair, no scan.
- **In memory:** the obvious.
- Gone since revision 1: `AttemptCompletion.Tags` (review 9) and the `GetBacklogAsync` default.
- Contract tests: tags round trip, one and two pairs, paging with a tag filter stable under inserts, debounce replaces tags, delete and purge remove them, backlog counts and oldest due time per job and queue.

## 8. Breaking changes

None of the new members break anything. Behaviour: `cronlyn.queue.depth` counts per actual queue (fix). Schema: EF Core migration for `job_tags`. The renames this design relies on (`JobFilter`, `AddSecurity`, generic fluent options, error codes) belong to the FOUNDATION and carry its `!` commits.

## 9. Open questions

1. **Enqueue filters on several nodes for one occurrence.** *Recommended:* accept and document it (filters stay side-effect free). If SCHEDULING moves the compare-and-set before the insert, they run once.
2. **HttpClient span suppression** works with ParentBased samplers only. *Recommended:* ship it with the documented ceiling. A bulletproof fix is a tiny raw HTTP/1.1 client over `SslStream`, or a Slack/Teams secret kept out of the URL, and neither is available.
3. **`Failing` alerts are at most once** (event-driven, review 13). *Recommended:* accept; the health item (computed from storage) still shows the job as failing, and `MissedDeadline`/`NoRecentSuccess` catch a job that stays broken.

## 10. Overlaps

- **OPS / FOUNDATION:** `JobFilter.Tags`; `HealthItemKind` gains `Failing`, `Slow`, `MissedDeadline` and renames `Overdue` to `NoRecentSuccess`; `HealthItem` needs a job name, an execution id (for `Slow`), the time it started and a message (alerts send that message). OPS's `DeadLettered` item ("dead-lettered jobs exist", per job name) and `Failing` ("the last executions dead-lettered") both stay; the docs say how they differ. `get_job` gains `tags` and per-attempt `summary` and `metrics`; `list_jobs`, `retry_jobs` and `schedule_job` gain `tags`. HTTP takes `tag=key:value`. No `/v1/events`. The `CRN-INVALID-REQUEST` row of `docs/reference.md` is the FOUNDATION's; once merged, its "Raised when" gains bad tags, bad metrics, an unknown alert channel and a non-HTTPS webhook. The dashboard's health panel (OPS) shows the four new kinds; the Alerts panel only lists channels and the test button.
- **SCHEDULING:** `RecurringJobName` on `EnqueueContext` and `JobEvent`; occurrence creation order (Q1); a refused occurrence and a calendar skip share `Skipped` with `cronlyn.skip_reason`; `RequireSuccessBy` parses its cron like `RunOn`.
- **Architecture:** the team chat and webhooks external system, and the trust-boundary line (already in `cronlyn.architecture.json`).
