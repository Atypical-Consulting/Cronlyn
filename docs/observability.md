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

## Metrics

| Instrument | Type | Meaning |
| --- | --- | --- |
| `cronlyn.jobs.executed` | Counter | Attempts finished, whatever the outcome |
| `cronlyn.jobs.failed` | Counter | Attempts that failed |
| `cronlyn.jobs.duration` | Histogram, seconds | Duration of an attempt |
| `cronlyn.queue.depth` | Gauge | Jobs in the `Enqueued` state |

Every metric carries the job name and the queue as the tags `cronlyn.job.name` and `cronlyn.queue.name`.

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
| `Unhealthy` | The job's last success is older than the window, or it never succeeded and the window has passed since it was registered (or since its first execution, for a job without a schedule) |
| `Degraded` | Within the window, but the recurring job's last occurrence was skipped or expired, or an occurrence is more than the misfire threshold (1 minute) overdue: the job is missing runs |
| `Healthy` | Otherwise. A paused recurring job is only judged on its window |

Every Cronlyn check carries the `cronlyn` tag, so `app.MapHealthChecks("/health/cronlyn", new() { Predicate = c => c.Tags.Contains("cronlyn") })` exposes them on their own.
