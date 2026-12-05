# Design: events, tags, run reports, alerts and scheduling-lag metrics (v0.2.0)

Status: proposal for review. Nothing here is implemented yet. The scenarios are in `tests/Cronlyn.Specs/Features/LifecycleHooks.feature`, `TagsAndRunReports.feature`, `Alerts.feature`, and new scenarios at the end of `Observability.feature`, `Dashboard.feature` and `MCPServer.feature`. The user-facing pages are `docs/execution.md#lifecycle-hooks`, `docs/jobs.md#tags`, `docs/jobs.md#run-report`, `docs/alerts.md` (new), `docs/observability.md`, `docs/dashboard.md`, `docs/mcp.md`, `docs/security.md` and `docs/reference.md`.

Competitors matched: Hangfire client and state filters, `CaptureCulture`, job parameters and the community Hangfire.Tags (gaps-hangfire #2, #4); Quartz listeners, scheduling-lag metrics and `JobRunReport` (gaps-quartz #8, #10, #12); TickerQ integrations and monitors (gaps-tickerq #1).

## 1. The API surface

```csharp
namespace Cronlyn;

// ---------- 1. Lifecycle hooks

/// Runs before Cronlyn stores a new job, in the DI scope of the code that creates it; throwing vetoes the job.
public interface IEnqueueFilter
{
    Task OnEnqueueAsync(EnqueueContext context, CancellationToken cancellationToken);
}

/// The job about to be stored, as an enqueue filter sees it.
public sealed class EnqueueContext
{
    public string JobName { get; }
    public string? Payload { get; }                      // JSON, read-only
    public string Queue { get; }
    public DateTimeOffset DueAt { get; }
    public string? RecurringJobName { get; }             // set for a recurring occurrence
    public string? Tenant { get; set; }
    public IDictionary<string, string> Tags { get; }     // validated when the job is stored
    public IServiceProvider Services { get; }
}

/// Receives the state changes of jobs, after the storage has recorded them, on the process that made them.
public interface IJobEventHandler
{
    Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken);
}

public enum JobEventKind { Created, Started, Succeeded, RetryScheduled, DeadLettered, Cancelled, Skipped, Expired, Misfired }

public sealed record JobEvent
{
    public required JobEventKind Kind { get; init; }
    public required DateTimeOffset At { get; init; }
    public required string JobName { get; init; }
    public JobId? JobId { get; init; }                   // null for Misfired
    public string Queue { get; init; } = "default";
    public string? Tenant { get; init; }
    public int Attempt { get; init; }                    // 0 before the first attempt
    public AttemptOutcome? Outcome { get; init; }        // events that end an attempt
    public DateTimeOffset? DueAt { get; init; }          // Created: first due time; RetryScheduled: next attempt
    public string? ExceptionType { get; init; }          // RetryScheduled, DeadLettered
    public string? ExceptionMessage { get; init; }       // redacted
    public string? ErrorCode { get; init; }
    public string? RecurringJobName { get; init; }
    public DateTimeOffset? Occurrence { get; init; }     // Misfired
    public IReadOnlyDictionary<string, string> Tags { get; init; } = ...;
}

public sealed partial class CronlynBuilder
{
    public CronlynBuilder UseEnqueueFilter<TFilter>() where TFilter : class, IEnqueueFilter;
    public CronlynBuilder AddEventHandler<THandler>() where THandler : class, IJobEventHandler;
}

// ---------- 2. Tags

public sealed class EnqueueOptions
{
    public IReadOnlyDictionary<string, string>? Tags { get; init; }   // new
}

public sealed record JobExecution
{
    public IReadOnlyDictionary<string, string> Tags { get; init; }    // new
}

public sealed record JobQuery          // the OPS agent's public query type for IJobScheduler.QueryJobsAsync
{
    public IReadOnlyDictionary<string, string>? Tags { get; init; }   // new: a job matches when it has every pair
}

public sealed record RetryFilter
{
    public IReadOnlyDictionary<string, string>? Tags { get; init; }   // new
}

public sealed class JobContext
{
    public IReadOnlyDictionary<string, string> Tags { get; }          // new
    public void SetTag(string key, string value);                      // new: saved with the attempt's outcome

// ---------- 5. Run report (same class)
    public string? Summary { get; set; }                               // new: saved with the attempt's outcome, cut to 1000 characters
    public IReadOnlyDictionary<string, double> Metrics { get; }        // new
    public void SetMetric(string name, double value);                  // new
}

public sealed record JobAttempt
{
    public string? Summary { get; }                                    // new, read from the attempt's metadata
    public IReadOnlyDictionary<string, double> Metrics { get; }        // new, read from the attempt's metadata
}

// ---------- 3. Alerts and monitors

public sealed partial class CronlynBuilder
{
    public CronlynBuilder Alerts(Action<CronlynAlertsBuilder> configure);
}

public sealed class CronlynAlertsBuilder
{
    public CronlynAlertsBuilder AddSlack(string name, string webhookUrl);
    public CronlynAlertsBuilder AddTeams(string name, string webhookUrl);
    public CronlynAlertsBuilder AddWebhook(string name, string url, string? signingSecret = null);
    public IReadOnlyList<string> DefaultChannels { get; set; }   // [] by default
    public Uri? DashboardUrl { get; set; }                       // for the link in each message; none by default
}

public class JobBuilder
{
    public IReadOnlyList<string>? AlertChannels { get; set; }    // null: the default channels; []: no alert
    public int FailingAfter { get; set; } = 1;                   // dead-lettered executions in a row that open a Failing incident
    public TimeSpan? SlowAfter { get; set; }                     // a run longer than this opens a Slow incident
    public TimeOnly? SuccessDeadline { get; }                    // set by RequireSuccessBy
}

public static class JobBuilderExtensions                         // generic, so the chain keeps JobBuilder<TPayload> (review #3)
{
    public static T RequireSuccessBy<T>(this T job, TimeOnly deadline, string? timeZone = null, TimeSpan grace = default) where T : JobBuilder;
    // RequireSuccessWithin (shipped) moves here too, unchanged in meaning.
}

public enum IncidentKind { Failing, Slow, MissedDeadline, NoRecentSuccess }

public sealed record AlertIncident(string Id, string JobName, IncidentKind Kind, DateTimeOffset OpenedAt, string Message, JobId? JobId);

public sealed record AlertChannel(string Name, AlertChannelType Type);   // never the URL
public enum AlertChannelType { Slack, Teams, Webhook }

public sealed class AlertService
{
    public IReadOnlyList<AlertChannel> Channels { get; }
    public Task<IReadOnlyList<AlertIncident>> GetOpenIncidentsAsync(CancellationToken cancellationToken = default);
    public Task SendTestAsync(string channel, CancellationToken cancellationToken = default);   // audited "send-test-alert"
}

public static partial class CronlynErrorCodes
{
    public const string AlertFailed = "CRN-ALERT-FAILED";
}

// ---------- 4. Telemetry names (CronlynTelemetry)

public static partial class CronlynTelemetry
{
    public const string JobsStartDelay = "cronlyn.jobs.start_delay";        // histogram, s
    public const string JobsRunning = "cronlyn.jobs.running";               // up-down counter
    public const string JobsMisfired = "cronlyn.jobs.misfired";             // counter
    public const string QueueOldestDueAge = "cronlyn.queue.oldest_due_age"; // gauge, s
    public const string StorageDuration = "cronlyn.storage.duration";       // histogram, s
    public const string AlertsSent = "cronlyn.alerts.sent";                 // counter
    public const string AlertsFailed = "cronlyn.alerts.failed";             // counter
    public const string StorageOperationTag = "cronlyn.storage.operation";
    public const string AlertChannelTag = "cronlyn.alert.channel";
}
```

## 2. Lifecycle hooks

### One hook per moment, none that wraps execution

| Moment | Hook | Can change the job? | Runs where |
| --- | --- | --- | --- |
| Before a job is stored | `IEnqueueFilter` | Yes: tags, tenant, or veto by throwing | The creating code's DI scope |
| Around each attempt | `IJobMiddleware` (shipped) | Yes: skip, throw, wrap | The execution's DI scope |
| After a state change is recorded | `IJobEventHandler` | No | A new DI scope per event, on a background loop |

`IJobMiddleware` stays the only way to wrap an execution (review "strength to keep"). An event handler cannot wrap, delay or change anything; an enqueue filter runs before the job exists. Code that must run with the job, and may fail it, is a middleware; a reaction to a recorded fact is a handler.

### Hooks in use

```csharp
public sealed class CaptureCorrelation(ICorrelationAccessor correlation) : IEnqueueFilter
{
    public Task OnEnqueueAsync(EnqueueContext context, CancellationToken cancellationToken)
    {
        if (correlation.Id is { } id)
        {
            context.Tags["correlation"] = id;
        }

        return Task.CompletedTask;
    }
}

public sealed class NotifyOwnerOnDeadLetter(IOwnerNotifier owners) : IJobEventHandler
{
    public Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken)
        => jobEvent.Kind == JobEventKind.DeadLettered
            ? owners.NotifyAsync(jobEvent.JobName, jobEvent.ExceptionMessage, cancellationToken)
            : Task.CompletedTask;
}

cronlyn.UseEnqueueFilter<CaptureCorrelation>();
cronlyn.AddEventHandler<NotifyOwnerOnDeadLetter>();
```

### Enqueue filters: precise rules

- Run in registration order, once per job about to be stored, before the storage call: `EnqueueAsync`, `ScheduleAsync`, `TriggerRecurringAsync`, the first step of a chain, every fan-out branch, `BackfillAsync`, the MCP tool `schedule_job` and the dashboard (which all go through `IJobScheduler`), and every recurring occurrence a node creates.
- They do not run for continuations and compensations, which inherit the tags and the tenant of the job they follow, nor for retries and replays (same job).
- Resolved from the scope of the code that creates the job, so a filter can read the current request (`IHttpContextAccessor`, a scoped tenant accessor). Occurrences are created by a node, in a fresh scope with no request.
- Throwing vetoes: the exception reaches the caller and nothing is stored. A veto of a recurring occurrence stores the occurrence as `Skipped` with `cronlyn.skip_reason` = `vetoed: <message>`, like a holiday, so the occurrence still has exactly one execution and the health check sees it.
- A filter runs before deduplication: it also runs for a call that an idempotency key turns into "return the existing job".

### Events: delivery guarantees

- **Raised by the process that made the change, after the storage confirmed it.** A change whose storage call failed raises nothing; an outcome recorded after an outage raises its event then (scenario "Raise an event only once the storage has recorded the change").
- **At most once, in process.** Nothing is written to the storage for events. An event is lost if its process stops before the handlers ran it: a crash, or a shutdown that outlasts `HostOptions.ShutdownTimeout`. Notifications that must not be lost go through [alerts](#5-alerts-and-monitors), which are built on the storage, not on these events.
- **Ordered per process.** One background loop per process runs the events in the order that process recorded the changes; each event goes to the handlers in registration order, one after another. Across processes there is no order: the job is created by the web app and started by a worker. `At` and `Attempt` let a consumer order them.
- **Each handler call gets a new DI scope**, disposed after the call.
- **Exceptions** are logged (`JobEventHandlerFailed`, warning, with the handler type, the event kind and the job id, exception redacted). The next handler still runs; the job is never affected.
- **Back-pressure.** The loop holds at most 10,000 waiting events. Past that, new events are dropped and `JobEventsDropped` is logged at most once a minute with the count: a slow handler never slows a job or an enqueue.
- **Tests.** `WaitUntilIdleAsync` also waits for the loop to be empty, so assertions never race the handlers.
- **Inside an EF Core transaction.** `Created` is raised when `EnqueueAsync` returns, which is before your `CommitAsync`. If you roll back, the event was raised for a job that never existed. See open question Q1.

### Which change raises which event

| Kind | Raised by | When |
| --- | --- | --- |
| `Created` | The creating process | `EnqueueAsync` and friends stored a new job (not when a key returned an existing one), or a node created a recurring occurrence (the node whose insert won the occurrence key) |
| `Started` | The node that claimed it | The claim committed; `Attempt` is the new attempt |
| `Succeeded` | The running node | The success is recorded |
| `RetryScheduled` | The running node | A failed or timed-out attempt is recorded and another is due at `DueAt` |
| `DeadLettered` | The running node, or a caller | The last attempt failed or timed out, or a `DoNotRetry` exception or a `CRN-*` failure ended the job |
| `Cancelled` | The caller of `CancelAsync` (job not started) or the running node (job running) | The cancellation is recorded |
| `Skipped` | The running node (middleware), or the creating node (overlap, holiday, vetoed occurrence) | The skip is recorded |
| `Expired` | The node whose expiry pass moved it | The time-to-live ran out |
| `Misfired` | The node whose compare-and-set advanced the recurring job | One event per occurrence the misfire policy dropped; `JobId` is null, `Occurrence` is set |

"Attempt failed" from the brief is exactly `RetryScheduled` or `DeadLettered`: every failed or timed-out attempt raises one of the two, never both, and `Outcome` tells a timeout (`TimedOut`) from an exception (`Failed`). One event per recorded change keeps counting simple (`DeadLettered` events = dead-lettered jobs).

Changes that raise nothing, on purpose: `Scheduled` to `Enqueued` promotion (a storage batch that only counts), a debounce that updates a waiting job, a throttled or released attempt (the job runs again), a replay, a delete. Each is either noise or already in the audit log.

### Rejected

- **A durable event log in the storage** (outbox per state change, at least once). Every atomic storage method on every provider would append to it in the same transaction, and someone has to choose which node consumes it. The cost is high, and the use case that needs durability, telling people about failures, is served by alerts, which read the storage they already have.
- **Handlers inside the state-change transaction** (Hangfire `IApplyStateFilter`). It holds a transaction open during user code, and fires for changes that may still roll back.
- **One interface per event** (`IJobSucceededHandler`, ...) or virtual methods per event (Quartz `IJobListener`): nine members to implement or override for what a `switch` on `Kind` does.
- **A pre-start veto (`OnStarting`)**: a middleware that does not call `next` already skips the execution.
- **A post-enqueue hook (`OnCreated`)**: inside a caller's transaction it would run before the commit; the `Created` event says the same thing.

## 3. Tags (and why not "metadata" as well)

```csharp
await jobs.EnqueueAsync<ChargeOrder>(payload, new EnqueueOptions { Tags = new Dictionary<string, string> { ["order"] = "981" } });
var page = await jobs.QueryJobsAsync(new JobQuery { Tags = new Dictionary<string, string> { ["order"] = "981" } });
context.SetTag("batch", batchId);                                       // inside the job
```

**One concept, not two.** Hangfire has job parameters (key/value, not searchable) and the community Tags (searchable labels). Cronlyn has one: tags are string key/value pairs, carried on the execution, all searchable. A correlation id, a culture, an order number and a customer id are all tags. Bigger or private data belongs in the payload, which already has its permission (`PayloadPermission`). The name is "tags" because a tag is what you search by, and `key:value` is how Datadog, Grafana and the dashboard's search box write them. `JobExecution.Metadata` stays Cronlyn's own (trace parent, chain, LLM usage) and is not where user data goes.

**Rules.**

- Key: 1 to 64 characters among letters, digits, `.`, `_` and `-` (so `key:value` parses), case-sensitive; keys starting with `cronlyn.` are reserved. Value: 1 to 200 characters, no control characters. At most 20 tags a job. A bad tag throws `ArgumentException` naming it, as an empty tenant does today; nothing is stored. The MCP tool returns it as a validation error.
- **Redaction at write time.** Before a job is stored, and when a running job sets a tag, Cronlyn runs the [secret redactor](../mcp.md#secret-redaction) on `key=value`; if it finds a secret, the stored value is `[REDACTED]`. A secret never reaches storage, so search, the dashboard, MCP, events and logs are all safe without redacting on every read.
- **Visible to every reader.** Unlike the payload, tags are shown to every user with `jobs:read` and every agent: they are for identifiers, not personal data. Documented in `security.md#tags`.
- **Lifetime.** Kept across retries and replays; continuations and compensations inherit their parent's tags; a debounce replaces the waiting job's tags with the call's. Tags a running job sets with `SetTag` are saved with the attempt's outcome, whatever it is; a released attempt (dead node) loses them, like the rest of its outcome.
- **Search.** `JobQuery.Tags`: a job matches when it has every pair, exact and ordinal. Used by `IJobScheduler.QueryJobsAsync` (OPS), `CountJobsAsync`, `RetryFilter.Tags` (`RetryManyAsync`, `retry_jobs`), the dashboard (`?tag=order:981`, repeatable) and `list_jobs` (`tags`). No prefix or wildcard search: the index is exact.

**Rejected:** labels without a value (`["urgent"]`): `priority:urgent` says more and keeps one shape. Key-only search ("has tag order"): no use case yet, and it changes the index. Reading tags out of `JobBuilder.Properties`: that bag goes internal (review #11).

## 4. Run report

```csharp
public async Task ExecuteAsync(ImportPayload payload, JobContext context, CancellationToken cancellationToken)
{
    var result = await importer.RunAsync(payload.File, cancellationToken);
    context.Summary = $"Imported {result.Rows} rows, skipped {result.Skipped}";
    context.SetMetric("rows", result.Rows);
    context.SetMetric("skipped", result.Skipped);
}
```

- Saved with the attempt's outcome, whatever it is, so a failed attempt says how far it got. Shown per attempt on the dashboard's execution page and returned per attempt by `get_job`.
- `Summary` is cut to 1000 characters; redacted on display like log lines. Metric names follow the tag key rules, values are finite `double`s, at most 20 per attempt.
- Stored in the attempt's existing metadata (`cronlyn.summary`, `cronlyn.metric.<name>`), so **no storage change**; `JobAttempt.Summary` and `JobAttempt.Metrics` read them back.
- Run metrics are not exported to OpenTelemetry: instrument names built from user strings make unbounded cardinality. Export them from the job with your own `Meter` if needed.

**"Completed but reported failed" does not exist.** A job that failed throws. A second way to fail (Quartz's failed-without-throw) would need its own answer in retries, dead letter, continuations, alerts, metrics and the dashboard, for a case a summary covers ("Imported 1200 rows, 3 rejected"). Rejected for the same reason: a `Warning` outcome.

## 5. Alerts and monitors

### Package: core

Alerts live in `Cronlyn`, not a new `Cronlyn.Alerts`:

- The monitors must be in core anyway: `RequireSuccessWithin` and the new `RequireSuccessBy` drive the `cronlyn-job:<name>` health checks there. Splitting the channels into a package would split one model across two packages and add a registration step.
- The channels are three JSON shapes posted with `HttpClient` (in the BCL): no new dependency, not even `Microsoft.Extensions.Http`. One internal `HttpClient` over a `SocketsHttpHandler` with a 2-minute pooled connection lifetime, a 10-second timeout per post.
- NativeAOT and trimming: the bodies are serialized with System.Text.Json source generation; nothing is discovered by reflection.
- Rejected: `Cronlyn.Alerts`; also rejected, SDKs (Slack.NetStandard, Microsoft Graph): incoming webhooks need none, and an SDK would break AOT or add weight.

### Alerts in use

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.Alerts(alerts =>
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
        job.RequireSuccessBy(new TimeOnly(7, 0), "Europe/Brussels", grace: TimeSpan.FromMinutes(15));
        job.AlertChannels = ["oncall"];
    });
    cronlyn.AddHeartbeatJob(job => job.AlertChannels = []);
});
```

### One model: conditions, incidents, channels

A job declares **conditions**; when one is met an **incident** opens; each incident sends one message when it opens and one when it recovers to the job's **channels**.

| Incident kind | Opens when | Recovers when | Declared with |
| --- | --- | --- | --- |
| `Failing` | The job's last `FailingAfter` finished executions (succeeded or dead-lettered, newest by creation time) are all dead-lettered | An execution succeeds | `job.FailingAfter` (1 by default: the first dead letter) |
| `Slow` | An execution has been running longer than `SlowAfter` | That execution ends, whatever its outcome | `job.SlowAfter` (none by default) |
| `MissedDeadline` | No success since the previous deadline, at the deadline plus the grace, in the time zone | A success | `RequireSuccessBy(deadline, timeZone, grace)` |
| `NoRecentSuccess` | The last success is older than the window (the existing health rule) | A success | `RequireSuccessWithin(window)` (shipped) |

- **Relation to the health checks.** `MissedDeadline` and `NoRecentSuccess` are the same rules as the `cronlyn-job:<name>` check: the check reports `Unhealthy` exactly while one of them is open. `RequireSuccessBy` registers that check too. One rule, two outputs: a health endpoint and a message.
- **Timeouts.** No separate "alert on timeout" rule: a timed-out attempt is a failed attempt. When the job is dead-lettered by it, the `Failing` message says "timed out after 30 s"; a run that takes too long is `Slow`, before any timeout kills it. A message per timed-out attempt would page for attempts that a retry then fixes. See Q3.
- **Which jobs alert.** A job alerts to `job.AlertChannels`, or to `alerts.DefaultChannels` when it does not set them; `[]` turns its alerts off. Without channels nothing is evaluated: zero cost when unused. A channel name that is not registered fails the start.
- **Evaluation.** Every node checks every 15 seconds the conditions of the jobs it has in its code (registry), from what the storage holds: one query per condition and job. Client-mode apps check nothing.

### Deduplication across nodes, with no new storage member

Every incident has an id computed from the storage, the same on every node:

| Kind | Incident id |
| --- | --- |
| `Failing` | `<job>:failing:<id of the last success before the streak, or "none">` |
| `Slow` | `<job>:slow:<execution id>` |
| `MissedDeadline` | `<job>:deadline:<deadline instant, UTC>` |
| `NoRecentSuccess` | `<job>:window:<last success time, or "never">` |

- **Who sends.** The node that sees a condition first calls `IncrementCounterAsync("alert:<incident id>:<channel>:open:0", 1, ...)` (atomic, shipped); only the call that gets 1 sends. The same goes for the recovery (`...:recovered:0`). So exactly one node sends each message to each channel.
- **Open state.** The sender stores the open incident with `SetValueAsync("alerts", "<job>:<kind>", <incident json>)`; recovery deletes it (sets it empty). The dashboard and `AlertService.GetOpenIncidentsAsync` read these keys for the registered jobs: no listing needed.
- **Failed posts, at least once.** After a successful post the sender stores `delivered` for that message and channel. A message not delivered is retried in rounds of 2 minutes for 1 hour: round `n` is taken by the node that gets 1 from `...:open:<n>`. A duplicate is possible only if a node posts and dies before storing `delivered`. Each failure logs `AlertNotSent` (channel name, HTTP status, never the URL) and counts `cronlyn.alerts.failed`.
- **Rejected:** a compare-and-set storage member (`TrySetValueAsync`) and an incidents table: every provider would implement them, and the counters already give a winner per message. An election of one "alerting node": Cronlyn has no leader, and adding one for this is not worth it.

### Channels and messages

- **Slack** incoming webhook: `{"text": "..."}` in Slack `mrkdwn`.
- **Microsoft Teams** Workflows webhook: one Adaptive Card (`{"type":"message","attachments":[{"contentType":"application/vnd.microsoft.card.adaptive","content":{...}}]}`); the retired Office 365 connector `MessageCard` is not used.
- **Webhook**: a JSON body `{"event":"opened"|"recovered"|"test","incidentId","kind","jobName","jobId","openedAt","recoveredAt","message","url","sentAt"}`. With `signingSecret`, a header `X-Cronlyn-Signature: sha256=<hex HMAC-SHA256 of the body>`, so the receiver can check the post comes from you. This is the "one step further" over TickerQ, and it costs a few lines.
- Every message names the job, the kind, when it opened, the last error (type and redacted message) or the limit that was passed, and links the job's dashboard page when `DashboardUrl` is set.

### Secrets

- Webhook URLs (Slack's and Teams' carry their secret in the path) and signing secrets come from configuration and live in memory only: never stored, never logged, never shown in the dashboard (channels are listed by name and type), never in the audit log (target = channel name), never in an exception message (`HttpRequestException` text is cleaned of the URL before it is logged or thrown).
- `SecretRedactor` gains the Slack (`hooks.slack.com/services/...`) and Teams/Power Automate (`*.webhook.office.com/...`, `*.logic.azure.com/...` already caught by `sig=`) URL patterns, so a URL a job logs is redacted too.
- A URL must be HTTPS; `http://` is accepted only for `localhost` and loopback addresses (local test receivers). Anything else fails the start.

### Send a test alert

`AlertService.SendTestAsync("ops")` posts a test message at once, from the caller, and throws `CronlynException` `CRN-ALERT-FAILED` (channel name and HTTP status or timeout, never the URL) when the channel refuses it; an unknown channel is an `ArgumentException`. Audited as `send-test-alert`, target the channel name, from code, the dashboard (Alerts panel, `jobs:write`) or, if OPS adds it, an MCP tool.

## 6. Scheduling-lag metrics and storage spans

| Instrument | Type | Meaning | Tags |
| --- | --- | --- | --- |
| `cronlyn.jobs.start_delay` | Histogram, s | How late each attempt started: claim time minus due time (0 when on time) | job, queue |
| `cronlyn.jobs.running` | UpDownCounter | Attempts running on this node | job, queue |
| `cronlyn.jobs.misfired` | Counter | Occurrences a misfire policy dropped | job |
| `cronlyn.queue.oldest_due_age` | Gauge, s | How long the oldest `Enqueued` job has been due; absent when none | job, queue |
| `cronlyn.storage.duration` | Histogram, s | Duration of each storage call | `cronlyn.storage.operation`, `error.type` on failure |
| `cronlyn.alerts.sent` | Counter | Messages a channel accepted | `cronlyn.alert.channel` |
| `cronlyn.alerts.failed` | Counter | Posts a channel refused or that timed out | `cronlyn.alert.channel` |

- Names follow the shipped `cronlyn.jobs.*` and `cronlyn.queue.*` pattern; tags reuse `cronlyn.job.name` and `cronlyn.queue.name`.
- `oldest_due_age` is computed when observed, from the oldest due time a node last read (every 15 seconds, with the depth), so it keeps growing between reads and is exact while the backlog does not change. The same read fixes `cronlyn.queue.depth`, which today counts per job name under the job's configured queue and so misses a job enqueued with `EnqueueOptions.Queue`.
- **Storage spans.** Each storage call made while an `Activity` is current gets a child span `cronlyn.storage.<operation>` (kind `Client`, attribute `cronlyn.storage.operation`): an enqueue inside an HTTP request, a completion inside an execution span. The polling loop runs outside any trace, so idle nodes produce no spans; its calls are in the histogram. Operation names are the `IJobStorage` method names in snake case without `Async` (`enqueue`, `acquire_batch`, `complete_attempt`, ...).
- Implemented by one internal decorator around the registered `IJobStorage` (hand-written, no `DispatchProxy`, which is not AOT-safe).
- Rejected: one span per storage call always (a span per second per node of noise), and Quartz's per-trigger metrics (Cronlyn has no trigger objects).

## 7. Storage changes (every provider)

The storage layer may become internal (review #1); these members are then internal too.

| Member | Change | Semantics |
| --- | --- | --- |
| `NewJob.Tags` | New, `IReadOnlyDictionary<string, string>`, empty by default | Stored atomically with the job. With `Debounce`, a holder that is updated takes the new job's tags. |
| `JobExecution.Tags` | New | The job's tags, read with the job (`GetJobAsync`, `GetJobsAsync`, `QueryJobsAsync`, leases). |
| `JobQuery.Tags` | New, `IReadOnlyDictionary<string, string>?` | `QueryJobsAsync` and `CountJobsAsync` return only jobs that have every pair (exact, ordinal). Same order and cursor contract as today. |
| `AttemptCompletion.Tags` | New, `IReadOnlyDictionary<string, string>?` | When not null, replaces the job's tags in the same atomic, fenced completion. |
| `DeleteJobAsync`, `PurgeFinishedJobsAsync` | Behaviour | Also delete the job's tags. |
| `GetBacklogAsync(CancellationToken)` | New member, returns `IReadOnlyList<QueueBacklog>`, `QueueBacklog(string JobName, string Queue, long Count, DateTimeOffset OldestDueAt)` | The `Enqueued` jobs grouped by job name and queue: how many, and the earliest `DueAt`. Read-only. A default implementation pages through `QueryJobsAsync`; providers override it with one grouped query. |

- **EF Core**: a `job_tags` table (`JobId`, `Key`, `Value`), primary key (`JobId`, `Key`), index (`Key`, `Value`, `JobId`); a tag filter is one `EXISTS` per pair. `GetBacklogAsync` is one `GROUP BY JobName, Queue` on the existing `(State, Queue, DueAt, Id)` index. A migration adds the table.
- **Redis**: a sorted set per pair, `{cronlyn}:jobs:tag:<key>:<value>`, scored like `jobs:name:<name>`, written and removed by the enqueue, completion, delete and purge scripts; a query scans the smallest matching set. `GetBacklogAsync` reads the `Enqueued` index.
- **In memory**: the obvious.
- **No change** for events (raised by the engine from what the storage methods already return, plus a `GetJobsAsync` for expired ids and a read-back of a created occurrence, both only when a handler is registered), run reports (attempt metadata), alerts (counters and values) and storage spans (decorator).
- Contract tests in `tests/Cronlyn.Storage.Tests`: tags round trip, filter with one and two pairs, paging stable under inserts with a tag filter, completion replaces tags, delete and purge remove them, debounce replaces them, backlog counts and oldest due time per job and queue.

## 8. Changes to existing behaviour (breaking or not)

- **Not breaking:** every new member is additive; `RequireSuccessWithin` keeps its meaning.
- **Binary breaking:** `RequireSuccessWithin` moves to the generic extension class with the other fluent options (review #3).
- **Behaviour:** `cronlyn.queue.depth` is counted per actual queue (fix); `IJobStorage` gains members (internal if review #1 lands; otherwise a break for third-party providers, softened by the `GetBacklogAsync` default).
- **Schema:** EF Core needs a migration for `job_tags`.

## 9. Open questions (with the recommended answer)

1. **`Created` inside a caller's EF Core transaction** is raised before the caller commits. *Recommended:* document it and keep it. Deferring needs an EF transaction interceptor the app must register, for a corner case; handlers that care can check `GetJobAsync`.
2. **Should enqueue filters run for continuations?** *Recommended:* no; they inherit tags and tenant. A filter capturing "the current request" would capture the worker's empty context instead.
3. **A per-attempt timeout alert?** *Recommended:* no, see "Timeouts". If wanted later, it is one more incident kind (`TimedOut`, recovers on the next attempt that does not time out), with no new storage.
4. **Alert check interval** (15 seconds, fixed). *Recommended:* fixed, like the depth read and the misfire threshold; a setting when someone needs it.
5. **MCP tool for alerts** (`list_incidents`, `send_test_alert`). *Recommended:* leave `send_test_alert` out (an agent in a loop could spam a channel); `list_incidents` fits OPS's "jobs needing attention" tool if they add one.

## 10. Overlaps with other areas

- **OPS (scheduler API, HTTP API, MCP):** `IJobScheduler.QueryJobsAsync(JobQuery, ct)` is theirs; this design only adds `JobQuery.Tags` (field name `Tags`, `IReadOnlyDictionary<string, string>?`) and expects `RetryFilter` (or whatever replaces it) to carry `Tags` too. Their HTTP API and new MCP tools should accept the same `tags` filter (`tag=key:value`, repeatable, in query strings; a JSON object in tools). `get_job` gains `tags` and per-attempt `summary` and `metrics`. A "jobs needing attention" tool would list open alert incidents (`AlertService.GetOpenIncidentsAsync`).
- **SCHEDULING (schedules, calendars):** runtime recurring schedules create occurrences, so enqueue filters run for them and `Misfired` names the recurring job; if a job can have several schedules, `Misfired` and `JobEvent.RecurringJobName` must carry the schedule's id rather than the job name. A calendar veto and an enqueue-filter veto both end in `Skipped` with `cronlyn.skip_reason`: keep that one convention. `RequireSuccessBy` reads a time zone like `RunOn`; a business calendar could later exempt non-working days from a deadline.
- **Architecture:** a new external system (team chat and webhook receivers) and a trust-boundary line (webhook URLs are secrets).
