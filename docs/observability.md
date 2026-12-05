# Observability

Cronlyn instruments itself with the .NET observability APIs: an `ActivitySource` and a `Meter` named `Cronlyn`, and `ILogger`. No extra Cronlyn package is needed: you send them where you already send the rest of your telemetry.

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource("Cronlyn"))
    .WithMetrics(metrics => metrics.AddMeter("Cronlyn"));
```

## Traces

Each execution produces a span. That span carries a link (`ActivityLink`) to the span that was current when the job was enqueued, so a job running later on another node still connects to the HTTP request that created it.

A failed attempt sets the span's status to `Error` with the exception's message, and adds an `exception` event (`exception.type`, `exception.message`, `exception.stacktrace`). Secrets in the message and the stack trace are replaced by `[REDACTED]` first, with the same [redactor](mcp.md#secret-redaction) as the dashboard; LLM call spans do the same.

LLM calls get spans, under the same `Cronlyn` source, that follow the OpenTelemetry GenAI conventions; see [LLM jobs](llm-jobs.md#tracing).

Each storage call made while a span is current gets a child span `cronlyn.storage.<operation>` (kind `Client`, attribute `cronlyn.storage.operation`): an enqueue inside an HTTP request appears under that request, the recording of an outcome under the execution's span. The nodes' polling loop runs outside any trace, so an idle node produces no spans; its storage calls are measured by `cronlyn.storage.duration`. The operation names are `enqueue`, `enqueue_batch`, `acquire_batch`, `complete_attempt`, `heartbeat` and the other storage calls, in snake case.

## Metrics

| Instrument | Type | Meaning |
| --- | --- | --- |
| `cronlyn.jobs.executed` | Counter | Attempts finished, whatever the outcome |
| `cronlyn.jobs.failed` | Counter | Attempts that failed |
| `cronlyn.jobs.duration` | Histogram, seconds | Duration of an attempt |
| `cronlyn.jobs.start_delay` | Histogram, seconds | How late an attempt started: the time it was claimed minus the time it was due (0 when on time) |
| `cronlyn.jobs.running` | UpDownCounter | Attempts running on this node |
| `cronlyn.jobs.misfired` | Counter | Recurring occurrences the [misfire policy](scheduling.md#misfires) dropped |
| `cronlyn.queue.depth` | Gauge | Jobs in the `Enqueued` state |
| `cronlyn.queue.oldest_due_age` | Gauge, seconds | How long the oldest `Enqueued` job has been due; not reported when none waits |
| `cronlyn.storage.duration` | Histogram, seconds | Duration of a storage call, tagged `cronlyn.storage.operation`, and `error.type` when it failed |
| `cronlyn.alerts.sent` | Counter | [Alert](alerts.md) messages a channel accepted, tagged `cronlyn.alert.channel` |
| `cronlyn.alerts.failed` | Counter | Alert posts a channel refused or that got no answer, tagged `cronlyn.alert.channel` |

The job metrics carry the job name and the queue as the tags `cronlyn.job.name` and `cronlyn.queue.name` (`cronlyn.jobs.misfired` only the job name). The queue gauges count the jobs per job name and actual queue, including a queue chosen with `EnqueueOptions.Queue`; each node reads them from the storage every 15 seconds, and `cronlyn.queue.oldest_due_age` keeps growing between reads.

`cronlyn.jobs.start_delay` and `cronlyn.queue.oldest_due_age` answer "are jobs waiting?": the first for the jobs that started, the second for those still waiting, such as a paused queue or one without free workers.

## Logs

Logs written through `ILogger` during an execution carry the job id, the job name and the attempt number as the scope properties `JobId`, `JobName` and `Attempt`. You can filter all the logs of one execution in your log tool, and the [dashboard](dashboard.md#logs-and-progress) shows them live.

Cronlyn's own logs (categories `Cronlyn.*`) pass exceptions through the same redactor: the exception they log carries the redacted message and stack trace. Your job's own log lines reach your logging providers as they are; the dashboard and the MCP tools redact them when they show them.

## Health checks

```csharp
builder.Services.AddHealthChecks().AddCronlyn();
```

This registers the `cronlyn-storage` check, which reports `Unhealthy` when the storage provider is unreachable.

### Per-job health

A job that must succeed regularly says so with `RequireSuccessWithin`, and `AddCronlyn()` registers a `cronlyn-job:<name>` check for it:

```csharp
cronlyn.AddNightlyReportJob(job => job
    .RunOn("0 2 * * *")
    .RequireSuccessWithin(TimeSpan.FromHours(25)));

builder.Services.AddHealthChecks().AddCronlyn();
```

| Status | When |
| --- | --- |
| `Unhealthy` | The job's last success is older than the window, or it never succeeded and the window has passed since its first recurring job was created (or since its first execution, for a job without a schedule); or the latest occurrence of its `RequireSuccessBy` deadline plus grace passed with no success since the occurrence before |
| `Degraded` | Within the window, but the last occurrence of one of its recurring jobs was skipped or expired, or an occurrence is more than the misfire threshold (1 minute) overdue: the job is missing runs. The description names that recurring job |
| `Healthy` | Otherwise. A paused recurring job is only judged on its window. Once every recurring job of the job has [ended](scheduling.md#start-end-and-a-maximum-number-of-occurrences) (end date or maximum number of occurrences), no success is expected and the window is no longer judged |

A job that must succeed by a deadline says so with `RequireSuccessBy`, whose deadlines are a cron expression; it registers the same check:

```csharp
cronlyn.AddImportRatesJob(job => job.RequireSuccessBy("0 7 * * 1-5", "Europe/Brussels", grace: TimeSpan.FromMinutes(15)));
```

On a weekday, the check is `Unhealthy` from 07:15 (Brussels time) until the job succeeds, when it has not succeeded since the previous deadline. These rules are also the `NoRecentSuccess` and `MissedDeadline` items of the scheduler's health (`IJobScheduler.GetHealthAsync`). To be told in Slack or Teams when a job's check turns, and when the job keeps failing or runs too long, see [Alerts](alerts.md).

Every Cronlyn check carries the `cronlyn` tag, so `app.MapHealthChecks("/health/cronlyn", new() { Predicate = c => c.Tags.Contains("cronlyn") })` exposes them on their own.
