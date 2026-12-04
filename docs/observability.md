# Observability

Cronlyn instruments itself with the .NET observability APIs: an `ActivitySource` and a `Meter` named `Cronlyn`, and `ILogger`. No extra Cronlyn package is needed: you send them where you already send the rest of your telemetry.

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource("Cronlyn"))
    .WithMetrics(metrics => metrics.AddMeter("Cronlyn"));
```

## Traces

Each execution produces a span. That span carries a link (`ActivityLink`) to the span that was current when the job was enqueued, so a job running later on another node still connects to the HTTP request that created it.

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

## Health checks

```csharp
builder.Services.AddHealthChecks().AddCronlyn();
```

This registers the `cronlyn-storage` check, which reports `Unhealthy` when the storage provider is unreachable.
